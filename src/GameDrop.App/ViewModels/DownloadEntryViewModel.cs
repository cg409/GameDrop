using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using GameDrop.App.Infrastructure;
using GameDrop.App.Services;

namespace GameDrop.App.ViewModels
{
    /// <summary>
    /// Likely bottleneck behind a transfer that is running well below the
    /// user's own usual download speed.
    /// </summary>
    public enum DownloadLimitKind
    {
        None = 0,
        Peers,
        Connection,
        OtherDownloads
    }

    public sealed class TorrentFileProgressViewModel : ObservableObject
    {
        private readonly bool _isDirect;
        private double _progress;
        private bool _included;
        private bool _isComplete;
        private long _length;
        private bool _sizeKnown;

        public TorrentFileProgressViewModel(TorrentPreviewFile file, bool isDirect = false)
        {
            if (file == null)
            {
                throw new ArgumentNullException(nameof(file));
            }

            _isDirect = isDirect;
            Path = file.Path;
            DisplayPath = file.DisplayPath;
            Name = file.Name;
            Directory = file.Directory;
            _length = file.Size;
            _sizeKnown = file.SizeKnown;
            Included = true;
        }

        public string Path { get; private set; }
        public string DisplayPath { get; private set; }
        public string Name { get; private set; }
        public string Directory { get; private set; }

        public long Length
        {
            get { return _length; }
            private set
            {
                if (SetProperty(ref _length, value))
                {
                    OnPropertyChanged("SizeText");
                }
            }
        }

        public bool SizeKnown
        {
            get { return _sizeKnown; }
            private set
            {
                if (SetProperty(ref _sizeKnown, value))
                {
                    OnPropertyChanged("SizeText");
                }
            }
        }

        public string SizeText
        {
            get { return SizeKnown ? Formatters.Bytes(Length) : "Unknown size"; }
        }

        public string FolderText
        {
            get
            {
                if (_isDirect)
                {
                    return "direct download";
                }

                return string.IsNullOrWhiteSpace(Directory) ? "root of torrent" : Directory;
            }
        }

        public bool Included
        {
            get { return _included; }
            set
            {
                if (SetProperty(ref _included, value))
                {
                    OnPropertyChanged("StatusText");
                    OnPropertyChanged("StatusTone");
                }
            }
        }

        public double Progress
        {
            get { return _progress; }
            set
            {
                var clamped = Math.Max(0d, Math.Min(100d, value));
                if (SetProperty(ref _progress, clamped))
                {
                    OnPropertyChanged("ProgressText");
                    OnPropertyChanged("StatusText");
                    OnPropertyChanged("StatusTone");
                }
            }
        }

        public bool IsComplete
        {
            get { return _isComplete; }
            private set
            {
                if (SetProperty(ref _isComplete, value))
                {
                    OnPropertyChanged("StatusText");
                    OnPropertyChanged("StatusTone");
                }
            }
        }

        public string ProgressText
        {
            get { return ((int)Math.Round(Progress)) + "%"; }
        }

        public string StatusText
        {
            get
            {
                if (!Included)
                {
                    return "skipped";
                }

                if (IsComplete || Progress >= 99.999d)
                {
                    return "done";
                }

                return ProgressText;
            }
        }

        public StatusTone StatusTone
        {
            get
            {
                if (!Included)
                {
                    return StatusTone.Neutral;
                }

                if (IsComplete || Progress >= 99.999d)
                {
                    return StatusTone.Good;
                }

                return Progress > 0d ? StatusTone.Info : StatusTone.Neutral;
            }
        }

        public void Update(TorrentFileProgress snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            if (snapshot.Length > 0)
            {
                SizeKnown = true;
                Length = snapshot.Length;
            }

            Included = snapshot.Included;
            Progress = snapshot.Progress;
            IsComplete = snapshot.Included && snapshot.Progress >= 99.999d;
        }
    }

    /// <summary>
    /// Queue and portal row backed by one live download (a torrent or a direct
    /// HTTP transfer). A single DispatcherTimer in the downloads page calls
    /// <see cref="Refresh"/>; the row only reads the shared stats snapshot.
    /// </summary>
    public sealed class DownloadEntryViewModel : ObservableObject
    {
        private IQueueDownload _download;
        private bool _isDirect;
        private bool _scheduled;
        private string _scheduledReason;
        private bool _resumeScheduled;
        private bool _sizeKnown;
        private string _title;
        private string _detail;
        private string _savePath;
        private string _magnetUri;
        private string _infoHash;
        private string _comment;
        private DateTimeOffset _addedAt;
        private long _totalSize;
        private long _selectedSize;
        private int _fileCount;
        private int _selectedFileCount;
        private IList<string> _selectedPaths;
        private IList<string> _trackers;
        private bool _userPaused;
        private bool _resumePaused;
        private TorrentTransferState _state;
        private double _progress;
        private string _progressDetail;
        private string _errorMessage;
        private long _downloadRate;
        private long _uploadRate;
        private long _downloadedBytes;
        private long _uploadedBytes;
        private int _peers;
        private int _seeds;
        private int _leeches;
        private int _connections;
        private int _uploadingTo;
        private InstallOptions _installOptions = new InstallOptions();

        private const double SlowFractionOfBaseline = 0.4d;
        private const double RecoverFractionOfBaseline = 0.6d;
        private const double MinimumBaselineBytesPerSecond = 16d * 1024d;
        private const double SlowSustainSeconds = 4d;
        private const int HealthySwarmConnections = 5;
        private const int HealthySwarmSeeds = 3;

        private bool _isSlow;
        private string _diagnosisText = string.Empty;
        private DownloadLimitKind _limitKind = DownloadLimitKind.None;
        private DateTimeOffset? _slowSince;
        private double _speedBaselineBytesPerSecond;

        public DownloadEntryViewModel(IQueueDownload download)
            : this(download, null)
        {
        }

        public DownloadEntryViewModel(IQueueDownload download, InstallOptions installOptions)
        {
            if (download == null)
            {
                throw new ArgumentNullException(nameof(download));
            }

            Files = new ObservableCollection<TorrentFileProgressViewModel>();
            _installOptions = installOptions == null ? new InstallOptions() : installOptions.Clone();
            ApplyDownload(download);
            UnderlyingState = TorrentTransferState.Starting;
            ProgressDetail = download.IsDirect
                ? "Connecting to the server…"
                : "Waiting for the first pieces…";
            State = TorrentTransferState.Starting;
        }

        /// <summary>
        /// Creates a visible row before the engine has re-added the torrent or
        /// re-opened the direct file. This keeps saved downloads in the queue
        /// while they are being restored, instead of making them disappear on
        /// launch.
        /// </summary>
        public DownloadEntryViewModel(PersistedDownload record)
        {
            if (record == null)
            {
                throw new ArgumentNullException(nameof(record));
            }

            Files = new ObservableCollection<TorrentFileProgressViewModel>();
            _isDirect = record.IsDirect;
            _title = string.IsNullOrWhiteSpace(record.Name)
                ? (_isDirect ? "Download" : "Torrent download")
                : record.Name;
            _detail = "Saved download";
            _savePath = record.SavePath;
            _magnetUri = record.MagnetUri;
            _infoHash = _isDirect ? null : record.InfoHash;
            _selectedPaths = record.SelectedPaths ?? new List<string>();
            _userPaused = record.Paused;
            _resumePaused = record.Paused;
            _resumeScheduled = record.Scheduled && !record.Paused;
            _scheduled = _resumeScheduled;
            _scheduledReason = _scheduled ? "Waiting for the schedule" : null;
            _addedAt = record.AddedAt;
            UnderlyingState = TorrentTransferState.Starting;
            _installOptions = new InstallOptions
            {
                AutoInstall = record.AutoInstall,
                InstallPath = record.InstallPath,
                AllowVisualCpp = record.AllowVisualCpp,
                AllowDirectX = record.AllowDirectX,
                UacAcknowledged = record.UacAcknowledged,
                LimitMemoryTo2Gb = record.LimitMemoryTo2Gb
            };
            if (record.Paused)
            {
                ProgressDetail = "Restoring the paused download…";
            }
            else if (_scheduled)
            {
                ProgressDetail = "Restoring the scheduled download…";
            }
            else
            {
                ProgressDetail = "Restoring the download…";
            }

            State = _scheduled
                ? TorrentTransferState.Scheduled
                : TorrentTransferState.Starting;
        }

        public IQueueDownload Download
        {
            get { return _download; }
        }

        public bool IsDirect
        {
            get { return _isDirect; }
        }

        public string OutputFilePath
        {
            get { return _download == null ? null : _download.OutputFilePath; }
        }

        public string Title { get { return _title; } }

        public string Detail
        {
            get
            {
                if (_isDirect)
                {
                    return (IsSizeKnown
                        ? Formatters.Bytes(_selectedSize > 0 ? _selectedSize : _totalSize)
                        : "Size unknown") + "  ·  direct download";
                }

                return _detail;
            }
        }

        public string SavePath { get { return _savePath; } }
        public string MagnetUri { get { return _magnetUri; } }
        public string InfoHash { get { return _infoHash; } }
        public string Comment { get { return _comment; } }
        public DateTimeOffset AddedAt { get { return _addedAt; } }
        public long TotalSize { get { return _totalSize; } }
        public long SelectedSize { get { return _selectedSize; } }
        public int FileCount { get { return _fileCount; } }
        public int SelectedFileCount { get { return _selectedFileCount; } }
        public bool AutoInstall { get { return _installOptions != null && _installOptions.AutoInstall; } }

        /// <summary>
        /// True while the underlying transfer has a known total size. Direct
        /// downloads whose server does not send a length stay false until the
        /// response headers or the finished file reveal the size.
        /// </summary>
        public bool IsSizeKnown
        {
            get { return !_isDirect || _sizeKnown; }
        }

        /// <summary>
        /// True while this transfer is waiting for the configured download
        /// schedule (whether the engine is parked or paused in the background).
        /// </summary>
        public bool IsScheduled
        {
            get { return _scheduled || _state == TorrentTransferState.Scheduled; }
        }

        public string ScheduledReason
        {
            get { return _scheduledReason; }
        }

        /// <summary>
        /// The raw state reported by the underlying engine. <see cref="State"/>
        /// overlays <see cref="TorrentTransferState.Scheduled"/> on top of it.
        /// </summary>
        public TorrentTransferState UnderlyingState { get; private set; }

        internal InstallOptions InstallOptions
        {
            get { return _installOptions == null ? new InstallOptions() : _installOptions.Clone(); }
        }

        public ObservableCollection<TorrentFileProgressViewModel> Files { get; private set; }

        internal IList<string> SelectedPaths
        {
            get { return _selectedPaths ?? new List<string>(); }
        }

        internal bool ResumePaused
        {
            get { return _resumePaused; }
        }

        internal bool ResumeScheduled
        {
            get { return _resumeScheduled; }
        }

        /// <summary>
        /// True only when the user paused this transfer. The engine briefly
        /// reports a paused state while a torrent is starting, so raw state
        /// cannot be used as the saved pause intent.
        /// </summary>
        internal bool UserPaused
        {
            get { return _userPaused; }
        }

        internal void SetUserPaused(bool paused)
        {
            _userPaused = paused;
        }

        internal bool IsPendingRestore
        {
            get { return _download == null; }
        }

        /// <summary>
        /// Marks this transfer as waiting for the schedule. The visible state
        /// stays Scheduled while the underlying transfer is active, paused or
        /// parked, and resolves back to the engine state once it finishes or
        /// fails (or the schedule is cleared).
        /// </summary>
        public void MarkScheduled(string reason)
        {
            var nextReason = string.IsNullOrWhiteSpace(reason)
                ? "Waiting for the schedule"
                : reason;
            var changed = !_scheduled
                || !string.Equals(_scheduledReason, nextReason, StringComparison.Ordinal);
            _scheduled = true;
            _scheduledReason = nextReason;
            if (changed)
            {
                OnPropertyChanged("IsScheduled");
                OnPropertyChanged("ScheduledReason");
            }

            if (_state != TorrentTransferState.Completed
                && _state != TorrentTransferState.Failed
                && _state != TorrentTransferState.Scheduled)
            {
                State = TorrentTransferState.Scheduled;
            }
            else
            {
                OnPropertyChanged("DisplayDetail");
            }
        }

        /// <summary>
        /// Drops the scheduled flag. The next <see cref="Refresh"/> resolves
        /// the visible state from the underlying engine.
        /// </summary>
        public void ClearScheduled()
        {
            var had = _scheduled || _scheduledReason != null || _state == TorrentTransferState.Scheduled;
            _scheduled = false;
            _scheduledReason = null;
            if (had)
            {
                OnPropertyChanged("IsScheduled");
                OnPropertyChanged("ScheduledReason");
            }

            if (_state == TorrentTransferState.Scheduled)
            {
                State = TorrentTransferState.Starting;
            }
            else if (had)
            {
                OnPropertyChanged("DisplayDetail");
            }
        }

        public string TotalSizeText
        {
            get
            {
                return IsSizeKnown
                    ? Formatters.Bytes(TotalSize)
                    : "Unknown size";
            }
        }

        public string SelectedSizeText
        {
            get
            {
                return IsSizeKnown
                    ? Formatters.Bytes(SelectedSize)
                    : "Unknown size";
            }
        }

        public string SelectedFilesText
        {
            get
            {
                return SelectedFileCount == FileCount
                    ? FileCount + (FileCount == 1 ? " file" : " files")
                    : SelectedFileCount + " of " + FileCount + " files";
            }
        }

        public string TitleInitial
        {
            get
            {
                return string.IsNullOrWhiteSpace(Title)
                    ? "?"
                    : Title.Substring(0, 1).ToUpperInvariant();
            }
        }

        public string AddedText
        {
            get { return AddedAt.ToString("d MMM, HH:mm"); }
        }

        public string TrackerSummary
        {
            get
            {
                if (_isDirect)
                {
                    return "Direct HTTP download";
                }

                var count = _trackers == null ? 0 : _trackers.Count;
                return count == 0 ? "DHT and peer exchange" : count + (count == 1 ? " tracker" : " trackers");
            }
        }

        /// <summary>Label for the source-identity cell in the detail pane.</summary>
        public string SourceInfoLabel
        {
            get { return _isDirect ? "SOURCE LINK" : "INFO HASH"; }
        }

        /// <summary>Value for the source-identity cell in the detail pane.</summary>
        public string SourceInfoText
        {
            get { return _isDirect ? _magnetUri : _infoHash; }
        }

        /// <summary>Label for the last details cell in the detail pane.</summary>
        public string TrackersLabel
        {
            get { return _isDirect ? "METHOD" : "TRACKERS"; }
        }

        /// <summary>Label for the connection cell in the detail pane.</summary>
        public string PeersLabel
        {
            get { return _isDirect ? "CONNECTION" : "PEERS"; }
        }

        public TorrentTransferState State
        {
            get { return _state; }
            private set
            {
                if (SetProperty(ref _state, value))
                {
                    OnPropertyChanged("StateText");
                    OnPropertyChanged("PortalStateText");
                    OnPropertyChanged("Tone");
                    OnPropertyChanged("IsActive");
                    OnPropertyChanged("IsDownloading");
                    OnPropertyChanged("IsPaused");
                    OnPropertyChanged("IsResumable");
                    OnPropertyChanged("IsComplete");
                    OnPropertyChanged("IsFailed");
                    OnPropertyChanged("IsScheduled");
                    OnPropertyChanged("ScheduledReason");
                    OnPropertyChanged("ShowProgress");
                    OnPropertyChanged("ShowPercent");
                    OnPropertyChanged("ShowToggle");
                    OnPropertyChanged("ShowClose");
                    OnPropertyChanged("ToggleText");
                    OnPropertyChanged("CloseText");
                    OnPropertyChanged("DisplayDetail");
                    OnPropertyChanged("DownloadRateText");
                    OnPropertyChanged("UploadRateText");
                    OnPropertyChanged("EtaText");
                }
            }
        }

        public double Progress
        {
            get { return _progress; }
            private set
            {
                var clamped = Math.Max(0d, Math.Min(100d, value));
                if (SetProperty(ref _progress, clamped))
                {
                    OnPropertyChanged("ProgressText");
                    OnPropertyChanged("DownloadedText");
                    OnPropertyChanged("ProgressSummary");
                    OnPropertyChanged("EtaText");
                }
            }
        }

        public string ProgressDetail
        {
            get { return _progressDetail; }
            private set
            {
                if (SetProperty(ref _progressDetail, value))
                {
                    OnPropertyChanged("DisplayDetail");
                }
            }
        }

        public string ErrorMessage
        {
            get { return _errorMessage; }
            private set { SetProperty(ref _errorMessage, value); }
        }

        public long DownloadRate
        {
            get { return _downloadRate; }
            private set
            {
                if (SetProperty(ref _downloadRate, value))
                {
                    OnPropertyChanged("DownloadRateText");
                    OnPropertyChanged("EtaText");
                    OnPropertyChanged("PortalStateText");
                }
            }
        }

        public long UploadRate
        {
            get { return _uploadRate; }
            private set
            {
                if (SetProperty(ref _uploadRate, value))
                {
                    OnPropertyChanged("UploadRateText");
                }
            }
        }

        public long DownloadedBytes
        {
            get { return _downloadedBytes; }
            private set
            {
                if (SetProperty(ref _downloadedBytes, value))
                {
                    // ProgressSummary combines DownloadedBytes with SelectedSize.
                    // Raise it here too: a refresh can update the byte count
                    // without the rounded percentage changing (or after the
                    // percentage was already set from restored fast-resume data).
                    OnPropertyChanged("ProgressSummary");
                    OnPropertyChanged("DownloadedText");
                }
            }
        }

        public long UploadedBytes
        {
            get { return _uploadedBytes; }
            private set
            {
                if (SetProperty(ref _uploadedBytes, value))
                {
                    OnPropertyChanged("UploadedText");
                }
            }
        }

        public int Peers
        {
            get { return _peers; }
            private set
            {
                if (SetProperty(ref _peers, value))
                {
                    OnPropertyChanged("PeerSummary");
                }
            }
        }

        public int Seeds
        {
            get { return _seeds; }
            private set
            {
                if (SetProperty(ref _seeds, value))
                {
                    OnPropertyChanged("PeerSummary");
                }
            }
        }

        public int Leeches
        {
            get { return _leeches; }
            private set
            {
                if (SetProperty(ref _leeches, value))
                {
                    OnPropertyChanged("PeerSummary");
                }
            }
        }

        public int Connections
        {
            get { return _connections; }
            private set
            {
                if (SetProperty(ref _connections, value))
                {
                    OnPropertyChanged("PeerSummary");
                    OnPropertyChanged("PortalStateText");
                }
            }
        }

        public int UploadingTo
        {
            get { return _uploadingTo; }
            private set { SetProperty(ref _uploadingTo, value); }
        }

        public bool CompletionNotified { get; set; }

        public string DisplayDetail
        {
            get
            {
                switch (State)
                {
                    case TorrentTransferState.Scheduled:
                        return string.IsNullOrWhiteSpace(ScheduledReason)
                            ? "Waiting for the schedule"
                            : ScheduledReason;
                    case TorrentTransferState.Paused:
                        return "Paused — resume to continue";
                    case TorrentTransferState.Failed:
                        return string.IsNullOrWhiteSpace(ErrorMessage)
                            ? "Download failed"
                            : ErrorMessage;
                    default:
                        return ProgressDetail;
                }
            }
        }

        public bool IsActive
        {
            get
            {
                return State == TorrentTransferState.Starting
                    || State == TorrentTransferState.Downloading
                    || State == TorrentTransferState.Paused
                    || State == TorrentTransferState.Verifying
                    || State == TorrentTransferState.Scheduled;
            }
        }

        public bool IsDownloading
        {
            get { return State == TorrentTransferState.Downloading; }
        }

        public bool IsPaused
        {
            get { return State == TorrentTransferState.Paused; }
        }

        public bool IsResumable
        {
            get
            {
                return State == TorrentTransferState.Paused
                    || State == TorrentTransferState.Stopped;
            }
        }

        public bool IsComplete
        {
            get { return State == TorrentTransferState.Completed; }
        }

        public bool IsFailed
        {
            get { return State == TorrentTransferState.Failed; }
        }

        public bool ShowProgress
        {
            get
            {
                return State == TorrentTransferState.Starting
                    || State == TorrentTransferState.Downloading
                    || State == TorrentTransferState.Paused
                    || State == TorrentTransferState.Verifying
                    || State == TorrentTransferState.Scheduled;
            }
        }

        public bool ShowPercent { get { return ShowProgress; } }

        public bool ShowToggle
        {
            get
            {
                return _download != null
                    && (State == TorrentTransferState.Starting
                        || State == TorrentTransferState.Downloading
                        || State == TorrentTransferState.Paused
                        || State == TorrentTransferState.Verifying
                        || State == TorrentTransferState.Stopped
                        || State == TorrentTransferState.Scheduled);
            }
        }

        /// <summary>
        /// Removal stays available for every row. Active transfers ask for
        /// confirmation before they are detached from the engine.
        /// </summary>
        public bool ShowClose
        {
            get { return true; }
        }

        public bool CanPauseResume
        {
            get
            {
                return _download != null
                    && (State == TorrentTransferState.Starting
                        || State == TorrentTransferState.Downloading
                        || State == TorrentTransferState.Paused
                        || State == TorrentTransferState.Verifying
                        || State == TorrentTransferState.Stopped
                        || State == TorrentTransferState.Scheduled);
            }
        }

        public string StateText
        {
            get
            {
                switch (State)
                {
                    case TorrentTransferState.Starting: return "starting";
                    case TorrentTransferState.Downloading: return "downloading";
                    case TorrentTransferState.Paused: return "paused";
                    case TorrentTransferState.Verifying: return "verifying";
                    case TorrentTransferState.Completed: return "completed";
                    case TorrentTransferState.Failed: return "failed";
                    case TorrentTransferState.Stopped: return "stopped";
                    case TorrentTransferState.Scheduled: return "scheduled";
                    default: return "starting";
                }
            }
        }

        public string PortalStateText
        {
            get
            {
                switch (State)
                {
                    case TorrentTransferState.Verifying: return "Verifying files";
                    case TorrentTransferState.Paused: return "Paused";
                    case TorrentTransferState.Completed: return "Completed";
                    case TorrentTransferState.Failed: return "Failed";
                    case TorrentTransferState.Stopped: return "Stopped";
                    case TorrentTransferState.Scheduled: return "Scheduled";
                    case TorrentTransferState.Starting:
                        return _isDirect ? "Connecting" : "Starting";
                    default:
                        if (DownloadRate > 0)
                        {
                            return "Downloading";
                        }

                        if (_isDirect)
                        {
                            return "Waiting for data";
                        }

                        return Connections > 0 ? "Waiting for data" : "Connecting";
                }
            }
        }

        public string ProgressText
        {
            get { return ((int)Math.Round(Progress)) + "%"; }
        }

        public string ProgressSummary
        {
            get
            {
                if (_isDirect && !IsSizeKnown)
                {
                    return Formatters.Bytes(DownloadedBytes) + " downloaded";
                }

                return Formatters.Bytes(DownloadedBytes) + " of " + Formatters.Bytes(SelectedSize);
            }
        }

        public string DownloadRateText
        {
            get
            {
                if (State == TorrentTransferState.Completed
                    || State == TorrentTransferState.Paused
                    || State == TorrentTransferState.Stopped
                    || State == TorrentTransferState.Failed
                    || State == TorrentTransferState.Scheduled)
                {
                    return "—";
                }

                return TorrentFormatting.Rate(DownloadRate);
            }
        }

        public string UploadRateText
        {
            get { return TorrentFormatting.Rate(UploadRate); }
        }

        public string DownloadedText
        {
            get { return ProgressSummary; }
        }

        public string UploadedText
        {
            get { return Formatters.Bytes(UploadedBytes); }
        }

        public string EtaText
        {
            get
            {
                if (State != TorrentTransferState.Downloading
                    || DownloadRate <= 0
                    || Progress >= 100d
                    || SelectedSize <= 0
                    || (_isDirect && !IsSizeKnown))
                {
                    return "—";
                }

                var remaining = Math.Max(0d, SelectedSize * (1d - Progress / 100d));
                return TorrentFormatting.Eta(remaining / DownloadRate);
            }
        }

        public string PeerSummary
        {
            get
            {
                if (_isDirect)
                {
                    return "Direct HTTP connection";
                }

                if (Connections > 0)
                {
                    return Connections + (Connections == 1 ? " connected" : " connected")
                        + "  ·  " + Seeds + " seeds";
                }

                return Peers + (Peers == 1 ? " known peer" : " known peers");
            }
        }

        /// <summary>
        /// True when this transfer has been downloading well below the user's
        /// own usual connection speed for several seconds.
        /// </summary>
        public bool IsSlow
        {
            get { return _isSlow; }
        }

        /// <summary>
        /// Likely reason for a slow transfer: not enough seeds/peers, the
        /// user's connection, or other downloads sharing the bandwidth.
        /// </summary>
        public DownloadLimitKind LimitKind
        {
            get { return _limitKind; }
        }

        /// <summary>
        /// Plain-language explanation shown in the transfer detail pane while
        /// <see cref="IsSlow"/> is true. Empty otherwise.
        /// </summary>
        public string DiagnosisText
        {
            get { return _diagnosisText; }
        }

        /// <summary>
        /// Called by the queue after it refreshes the row and updates the
        /// user's speed baseline. Classifies slowness relative to that baseline
        /// and explains whether the swarm or the connection is the likely
        /// limit. Safe to call at any time; pass null when no baseline exists.
        /// </summary>
        public void ApplySpeedBaseline(double? averageBytesPerSecond, long totalDownloadRate, DateTimeOffset now)
        {
            var hasBaseline = averageBytesPerSecond.HasValue
                && !double.IsNaN(averageBytesPerSecond.Value)
                && !double.IsInfinity(averageBytesPerSecond.Value)
                && averageBytesPerSecond.Value >= MinimumBaselineBytesPerSecond;
            _speedBaselineBytesPerSecond = hasBaseline ? averageBytesPerSecond.Value : 0d;

            if (!hasBaseline
                || State != TorrentTransferState.Downloading
                || DownloadRate <= 0)
            {
                _slowSince = null;
                ClearSlowDiagnosis();
                return;
            }

            var rate = (double)DownloadRate;
            var recovered = rate >= _speedBaselineBytesPerSecond * RecoverFractionOfBaseline;
            if (recovered)
            {
                _slowSince = null;
                ClearSlowDiagnosis();
                return;
            }

            var belowSlow = rate < _speedBaselineBytesPerSecond * SlowFractionOfBaseline;
            if (!belowSlow && !_isSlow)
            {
                // Between the slow and recovered thresholds: wait for a clear
                // signal instead of flipping the message on every sample.
                _slowSince = null;
                return;
            }

            if (!_slowSince.HasValue)
            {
                _slowSince = now;
            }

            if (!_isSlow && (now - _slowSince.Value).TotalSeconds < SlowSustainSeconds)
            {
                return;
            }

            SetSlowDiagnosis(ClassifySlowLimit(totalDownloadRate));
        }

        private DownloadLimitKind ClassifySlowLimit(long totalDownloadRate)
        {
            var aggregateSlow = totalDownloadRate <= 0
                || totalDownloadRate < _speedBaselineBytesPerSecond * RecoverFractionOfBaseline;

            if (_isDirect)
            {
                if (aggregateSlow)
                {
                    return DownloadLimitKind.Connection;
                }

                return totalDownloadRate > DownloadRate * 3L / 2L
                    ? DownloadLimitKind.OtherDownloads
                    : DownloadLimitKind.Connection;
            }

            var healthySwarm = Connections >= HealthySwarmConnections || Seeds >= HealthySwarmSeeds;
            if (!healthySwarm)
            {
                return DownloadLimitKind.Peers;
            }

            return aggregateSlow
                ? DownloadLimitKind.Connection
                : DownloadLimitKind.OtherDownloads;
        }

        private void SetSlowDiagnosis(DownloadLimitKind kind)
        {
            var text = BuildDiagnosisText(kind);
            var wasSlow = _isSlow;
            var kindChanged = _limitKind != kind;
            var textChanged = !string.Equals(_diagnosisText, text, StringComparison.Ordinal);
            _isSlow = true;
            _limitKind = kind;
            _diagnosisText = text;
            if (!wasSlow)
            {
                OnPropertyChanged("IsSlow");
            }

            if (kindChanged)
            {
                OnPropertyChanged("LimitKind");
            }

            if (textChanged)
            {
                OnPropertyChanged("DiagnosisText");
            }
        }

        private void ClearSlowDiagnosis()
        {
            if (!_isSlow && _limitKind == DownloadLimitKind.None && string.IsNullOrEmpty(_diagnosisText))
            {
                return;
            }

            _isSlow = false;
            _limitKind = DownloadLimitKind.None;
            _diagnosisText = string.Empty;
            OnPropertyChanged("IsSlow");
            OnPropertyChanged("LimitKind");
            OnPropertyChanged("DiagnosisText");
        }

        private string BuildDiagnosisText(DownloadLimitKind kind)
        {
            var usual = Formatters.Bytes((long)Math.Round(_speedBaselineBytesPerSecond)) + "/s";
            var current = TorrentFormatting.Rate(DownloadRate);
            switch (kind)
            {
                case DownloadLimitKind.Peers:
                    var peersText = Connections == 1 ? "connected peer" : "connected peers";
                    var seedsText = Seeds == 1 ? "seed" : "seeds";
                    return "Slower than your usual " + usual + " (" + current + " now). Only "
                        + Connections + " " + peersText + " and " + Seeds + " " + seedsText
                        + " — this torrent's swarm is the likely limit, not your connection.";
                case DownloadLimitKind.OtherDownloads:
                    return "Slower than your usual " + usual + " (" + current + " now). Other downloads are using most of your connection; this one should speed up when they finish.";
                default:
                    if (_isDirect)
                    {
                        return "Slower than your usual " + usual + " (" + current + " now). This is a direct server download, so the limit is likely your connection or the server.";
                    }

                    return "Slower than your usual " + usual + " (" + current + " now). Plenty of seeds and peers are connected, so your internet connection is the likely limit.";
            }
        }

        public string ToggleText
        {
            get
            {
                return State == TorrentTransferState.Paused
                    || State == TorrentTransferState.Stopped
                    ? "resume"
                    : "pause";
            }
        }

        public string CloseText
        {
            get
            {
                return State == TorrentTransferState.Completed
                    || State == TorrentTransferState.Failed
                    ? "close"
                    : "remove";
            }
        }

        public StatusTone Tone
        {
            get
            {
                switch (State)
                {
                    case TorrentTransferState.Downloading:
                    case TorrentTransferState.Starting:
                    case TorrentTransferState.Verifying:
                    case TorrentTransferState.Scheduled:
                        return StatusTone.Info;
                    case TorrentTransferState.Paused:
                        return StatusTone.Warning;
                    case TorrentTransferState.Completed:
                        return StatusTone.Good;
                    case TorrentTransferState.Failed:
                        return StatusTone.Danger;
                    default:
                        return StatusTone.Neutral;
                }
            }
        }

        /// <summary>
        /// Connects a saved row to the live engine after the torrent has been
        /// re-added or the direct file re-opened. The row keeps its place in
        /// the queue and its original added time, then starts reporting real
        /// progress.
        /// </summary>
        public void Attach(IQueueDownload download)
        {
            if (download == null)
            {
                throw new ArgumentNullException(nameof(download));
            }

            // Keep the original queue time; the fresh download was created
            // during this launch and would otherwise reset it.
            var addedAt = _addedAt;
            ApplyDownload(download);
            if (addedAt != default(DateTimeOffset))
            {
                _addedAt = addedAt;
            }

            UnderlyingState = TorrentTransferState.Starting;
            ProgressDetail = download.IsDirect
                ? "Resuming the download…"
                : "Resuming from the files already on disk…";
            State = _scheduled
                ? TorrentTransferState.Scheduled
                : TorrentTransferState.Starting;
            RaiseDownloadProperties();
            Refresh();
        }

        /// <summary>
        /// Marks a saved download as failed for this session. The record stays
        /// on disk so the next launch can try again; only an explicit user
        /// removal deletes it.
        /// </summary>
        public void MarkRestoreFailed(string message)
        {
            UnderlyingState = TorrentTransferState.Failed;
            ErrorMessage = string.IsNullOrWhiteSpace(message)
                ? "The download could not be resumed."
                : message;
            ProgressDetail = "Will try again next time GameDrop starts.";
            State = TorrentTransferState.Failed;
        }

        private void ApplyDownload(IQueueDownload download)
        {
            _download = download;
            _isDirect = download.IsDirect;
            _title = string.IsNullOrWhiteSpace(download.Name)
                ? (_isDirect ? "Download" : "Torrent download")
                : download.Name;
            _detail = BuildDetail(download);
            _savePath = download.SavePath;
            _magnetUri = download.MagnetUri;
            _infoHash = download.InfoHash;
            _comment = download.Comment;
            _addedAt = download.AddedAt;
            _totalSize = download.TotalSize;
            _selectedSize = download.SelectedSize;
            _fileCount = download.FileCount;
            _selectedFileCount = download.SelectedFileCount;
            _selectedPaths = download.SelectedPaths ?? new List<string>();
            _trackers = download.Trackers ?? new List<string>();
            _sizeKnown = !download.IsDirect
                || (download.Preview != null && download.Preview.SizeKnown)
                || download.TotalSize > 0;

            Files.Clear();
            var previewFiles = download.Preview == null ? null : download.Preview.Files;
            if (previewFiles != null)
            {
                foreach (var file in previewFiles)
                {
                    Files.Add(new TorrentFileProgressViewModel(file, download.IsDirect));
                }
            }
        }

        private void RaiseDownloadProperties()
        {
            OnPropertyChanged("Download");
            OnPropertyChanged("IsDirect");
            OnPropertyChanged("OutputFilePath");
            OnPropertyChanged("Title");
            OnPropertyChanged("TitleInitial");
            OnPropertyChanged("Detail");
            OnPropertyChanged("SavePath");
            OnPropertyChanged("MagnetUri");
            OnPropertyChanged("InfoHash");
            OnPropertyChanged("Comment");
            OnPropertyChanged("SourceInfoLabel");
            OnPropertyChanged("SourceInfoText");
            OnPropertyChanged("TrackersLabel");
            OnPropertyChanged("PeersLabel");
            OnPropertyChanged("AddedText");
            OnPropertyChanged("TotalSize");
            OnPropertyChanged("SelectedSize");
            OnPropertyChanged("TotalSizeText");
            OnPropertyChanged("SelectedSizeText");
            OnPropertyChanged("SelectedFilesText");
            OnPropertyChanged("IsSizeKnown");
            OnPropertyChanged("IsScheduled");
            OnPropertyChanged("ScheduledReason");
            // ProgressSummary is computed from SelectedSize and DownloadedBytes.
            // Both usually stay at zero while a row is waiting to be restored,
            // so attaching a live download has to refresh it explicitly.
            OnPropertyChanged("ProgressSummary");
            OnPropertyChanged("DownloadedText");
            OnPropertyChanged("TrackerSummary");
            OnPropertyChanged("PeerSummary");
            OnPropertyChanged("ShowToggle");
            OnPropertyChanged("CanPauseResume");
        }

        private void SyncSizes(TorrentStats stats)
        {
            if (_download == null)
            {
                return;
            }

            var total = _download.TotalSize;
            var selected = _download.SelectedSize;
            var sizeKnown = _sizeKnown;
            if (_isDirect && !sizeKnown)
            {
                if ((_download.Preview != null && _download.Preview.SizeKnown)
                    || total > 0
                    || stats.State == TorrentTransferState.Completed)
                {
                    sizeKnown = true;
                }
            }

            if (total == _totalSize && selected == _selectedSize && sizeKnown == _sizeKnown)
            {
                return;
            }

            _totalSize = total;
            _selectedSize = selected;
            _sizeKnown = sizeKnown;
            OnPropertyChanged("TotalSize");
            OnPropertyChanged("SelectedSize");
            OnPropertyChanged("TotalSizeText");
            OnPropertyChanged("SelectedSizeText");
            OnPropertyChanged("IsSizeKnown");
            OnPropertyChanged("Detail");
            OnPropertyChanged("ProgressSummary");
            OnPropertyChanged("DownloadedText");
            OnPropertyChanged("EtaText");
        }

        public void Refresh()
        {
            if (_download == null)
            {
                return;
            }

            TorrentStats stats;
            try
            {
                stats = _download.GetStats();
            }
            catch (Exception exception)
            {
                UnderlyingState = TorrentTransferState.Failed;
                State = TorrentTransferState.Failed;
                ErrorMessage = exception.Message;
                ProgressDetail = "The download engine reported an error.";
                return;
            }

            if (_scheduled
                && (stats.State == TorrentTransferState.Completed
                    || stats.State == TorrentTransferState.Failed))
            {
                // The transfer ended on its own while it was waiting for the
                // schedule; that final state wins.
                _scheduled = false;
                _scheduledReason = null;
                OnPropertyChanged("IsScheduled");
                OnPropertyChanged("ScheduledReason");
            }

            UnderlyingState = stats.State;
            SyncSizes(stats);
            State = _scheduled ? TorrentTransferState.Scheduled : stats.State;
            Progress = stats.Progress;
            DownloadRate = stats.DownloadRate;
            UploadRate = stats.UploadRate;
            DownloadedBytes = stats.DownloadedBytes;
            UploadedBytes = stats.UploadedBytes;
            Peers = stats.Peers;
            Seeds = stats.Seeds;
            Leeches = stats.Leeches;
            Connections = stats.Connections;
            UploadingTo = stats.UploadingTo;
            ErrorMessage = stats.Error;
            ProgressDetail = BuildProgressDetail(stats);

            if (State != TorrentTransferState.Downloading || DownloadRate <= 0)
            {
                _slowSince = null;
                ClearSlowDiagnosis();
            }

            if (stats.Files.Count == Files.Count)
            {
                for (var index = 0; index < stats.Files.Count; index++)
                {
                    Files[index].Update(stats.Files[index]);
                }
            }
            else
            {
                for (var index = 0; index < stats.Files.Count; index++)
                {
                    if (index < Files.Count)
                    {
                        Files[index].Update(stats.Files[index]);
                    }
                }
            }
        }

        private static string BuildDetail(IQueueDownload download)
        {
            if (download.IsDirect)
            {
                var known = download.Preview != null && download.Preview.SizeKnown;
                var size = download.SelectedSize > 0 ? download.SelectedSize : download.TotalSize;
                return (known
                    ? Formatters.Bytes(size)
                    : "Size unknown") + "  ·  direct download";
            }

            if (download.SelectedFileCount < download.FileCount)
            {
                return Formatters.Bytes(download.SelectedSize) + " selected  ·  "
                    + download.SelectedFileCount + " of " + download.FileCount + " files";
            }

            return Formatters.Bytes(download.TotalSize) + "  ·  "
                + download.FileCount + (download.FileCount == 1 ? " file" : " files");
        }

        private string BuildProgressDetail(TorrentStats stats)
        {
            switch (stats.State)
            {
                case TorrentTransferState.Verifying:
                    return _isDirect
                        ? "Checking the file already on disk…"
                        : "Checking the files already on disk…";
                case TorrentTransferState.Completed:
                    return "Completed  ·  " + Formatters.Bytes(SelectedSize);
                case TorrentTransferState.Failed:
                    return string.IsNullOrWhiteSpace(stats.Error)
                        ? "The download failed."
                        : stats.Error;
                case TorrentTransferState.Paused:
                    return "Paused at " + ProgressText;
                case TorrentTransferState.Stopped:
                    return "Stopped";
            }

            if (_isDirect)
            {
                return BuildDirectProgressDetail(stats);
            }

            if (stats.DownloadRate <= 0)
            {
                return stats.Connections > 0
                    ? "Connected, waiting for piece data…"
                    : "Connecting to peers…";
            }

            var eta = stats.Progress >= 100d
                ? "finishing"
                : TorrentFormatting.Eta(
                    Math.Max(0d, SelectedSize * (1d - stats.Progress / 100d)) / stats.DownloadRate);

            return TorrentFormatting.Rate(stats.DownloadRate)
                + "  ·  " + eta + " left  ·  "
                + stats.Peers + (stats.Peers == 1 ? " peer" : " peers");
        }

        private string BuildDirectProgressDetail(TorrentStats stats)
        {
            var downloaded = Math.Max(0L, stats.DownloadedBytes);
            if (stats.DownloadRate <= 0)
            {
                if (downloaded > 0)
                {
                    var progressText = IsSizeKnown
                        ? Formatters.Bytes(downloaded) + " of " + Formatters.Bytes(SelectedSize)
                        : Formatters.Bytes(downloaded) + " downloaded";
                    return progressText + "  ·  waiting for data…";
                }

                return "Connecting to the server…";
            }

            if (IsSizeKnown && SelectedSize > 0)
            {
                var eta = stats.Progress >= 100d
                    ? "finishing"
                    : TorrentFormatting.Eta(
                        Math.Max(0d, SelectedSize * (1d - stats.Progress / 100d)) / stats.DownloadRate);
                return TorrentFormatting.Rate(stats.DownloadRate)
                    + "  ·  " + eta + " left  ·  "
                    + Formatters.Bytes(downloaded) + " of " + Formatters.Bytes(SelectedSize);
            }

            return TorrentFormatting.Rate(stats.DownloadRate)
                + "  ·  " + Formatters.Bytes(downloaded) + " downloaded";
        }
    }
}
