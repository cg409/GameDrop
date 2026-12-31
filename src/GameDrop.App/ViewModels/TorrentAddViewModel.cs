using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using GameDrop.App.Infrastructure;
using GameDrop.App.Services;
using MonoTorrent;

namespace GameDrop.App.ViewModels
{
    public sealed class TorrentStartedEventArgs : EventArgs
    {
        public TorrentStartedEventArgs(IQueueDownload download)
            : this(download, null)
        {
        }

        public TorrentStartedEventArgs(IQueueDownload download, InstallOptions installOptions)
        {
            Download = download;
            InstallOptions = installOptions;
        }

        public IQueueDownload Download { get; private set; }
        public InstallOptions InstallOptions { get; private set; }
    }

    public sealed class TorrentFileSelectionViewModel : ObservableObject
    {
        private readonly Action _selectionChanged;
        private readonly bool _isDirect;
        private bool _isSelected;

        public TorrentFileSelectionViewModel(
            TorrentPreviewFile file,
            Action selectionChanged,
            bool isDirect = false)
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
            Size = file.Size;
            SizeKnown = file.SizeKnown;
            _selectionChanged = selectionChanged;
            _isSelected = true;
        }

        public string Path { get; private set; }
        public string DisplayPath { get; private set; }
        public string Name { get; private set; }
        public string Directory { get; private set; }
        public long Size { get; private set; }
        public bool SizeKnown { get; private set; }

        public string SizeText
        {
            get { return SizeKnown ? Formatters.Bytes(Size) : "Unknown size"; }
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

        public bool IsSelected
        {
            get { return _isSelected; }
            set
            {
                if (SetProperty(ref _isSelected, value) && _selectionChanged != null)
                {
                    _selectionChanged();
                }
            }
        }
    }

    /// <summary>
    /// The qBittorrent-style pre-download dialog: resolve the magnet, show the
    /// torrent facts, choose a destination and choose which files to fetch.
    /// </summary>
    public sealed class TorrentAddViewModel : ObservableObject
    {
        private const string DefaultLoadingDetail =
            "The details come from other peers, so a cold magnet can take a minute.";

        private const string SlowLoadingDetail =
            "Still looking. Cold magnets can take a minute or two - the jokes are included free.";

        private static readonly string[] LoadingLines =
        {
            "Looking for peers…",
            "Asking the swarm very nicely…",
            "Shaking the DHT tree…",
            "Checking the couch cushions for seeds…",
            "Translating magnet into torrent-ish…",
            "Politely bothering the tracker…",
            "Warming up the metadata hamsters…",
            "Counting pieces, not sheep…",
            "Peer #47 says it is thinking about it…",
            "This magnet is taking the scenic route…",
            "Still faster than dial-up. Probably.",
            "The peers are gathering. Dramatic pause."
        };

        private static readonly string[] StartingLines =
        {
            "Warming up the download…",
            "Reserving a parking spot for the files…",
            "Telling the disk to make some room…",
            "Connecting the pipes…",
            "Briefing the data hamsters…",
            "Negotiating with the tracker…",
            "Checking the fast-resume luggage…",
            "Almost downloading. Hold onto your SSD.",
            "The swarm has been notified. They are putting on shoes.",
            "No, it is not frozen. It is being dramatic.",
            "Allocating pieces and looking busy…",
            "One moment. The bits are warming up."
        };

        private static readonly string[] DirectLoadingLines =
        {
            "Contacting the server…",
            "Reading the file details…",
            "Checking the download link…",
            "Asking the server for the file size…"
        };

        private static readonly string[] DirectStartingLines =
        {
            "Contacting the server…",
            "Opening the download…",
            "Getting the file ready…",
            "Almost downloading. Hold onto your SSD."
        };

        private readonly BitTorrentDownloadService _downloadService;
        private readonly IDialogService _dialogs;
        private readonly NotificationService _notifications;
        private readonly IAppLogger _logger;
        private readonly UserPreferencesService _preferences;
        private readonly DirectDownloadService _directService;
        private readonly Func<DateTimeOffset> _clock;
        private CancellationTokenSource _loadCancellation;
        private TorrentPreview _preview;
        private string _magnetUri;
        private string _name = "Magnet link";
        private bool _isDirect;
        private string _savePath;
        private bool _isLoading;
        private bool _isStarting;
        private string _loadingStatus = "Looking for peers…";
        private string _errorMessage;
        private string _infoHash;
        private string _sizeText;
        private string _fileCountText;
        private string _trackerText;
        private string _comment;
        private string _selectedSummary;
        private bool _updatingSelection;
        private int _generation;
        private readonly DispatcherTimer _loadingTicker;
        private readonly DispatcherTimer _startingTicker;
        private int _loadingLineIndex;
        private int _startingLineIndex;
        private string _loadingDetail = DefaultLoadingDetail;
        private string _startingStatus = StartingLines[0];
        private string _errorTitle = "This torrent could not be read";
        private bool _canRetry = true;

        public TorrentAddViewModel(
            BitTorrentDownloadService downloadService,
            IDialogService dialogs,
            NotificationService notifications,
            IAppLogger logger,
            UserPreferencesService preferences,
            DirectDownloadService directDownloadService = null,
            Func<DateTimeOffset> clock = null)
        {
            _downloadService = downloadService ?? throw new ArgumentNullException(nameof(downloadService));
            _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
            _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
            _logger = logger ?? NullAppLogger.Instance;
            _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
            _directService = directDownloadService;
            _clock = clock ?? (() => DateTimeOffset.Now);

            Files = new ObservableCollection<TorrentFileSelectionViewModel>();
            SavePath = ResolveDefaultDownloadFolder();
            _preferences.PreferencesChanged += (sender, args) => RaiseInstallModeState();

            _loadingTicker = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _loadingTicker.Tick += (sender, args) =>
            {
                if (!IsLoading)
                {
                    _loadingTicker.Stop();
                    return;
                }

                LoadingStatus = NextLine(IsDirect ? DirectLoadingLines : LoadingLines, ref _loadingLineIndex);
            };

            _startingTicker = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.8) };
            _startingTicker.Tick += (sender, args) =>
            {
                if (!IsStarting)
                {
                    _startingTicker.Stop();
                    return;
                }

                StartingStatus = NextLine(IsDirect ? DirectStartingLines : StartingLines, ref _startingLineIndex);
            };

            BrowseCommand = new RelayCommand(_ => Browse());
            SelectAllCommand = new RelayCommand(_ => SetAllSelected(true));
            SelectNoneCommand = new RelayCommand(_ => SetAllSelected(false));
            RetryCommand = new AsyncRelayCommand(RetryAsync, () => HasError && !IsBusy && CanRetry);
            DownloadCommand = new AsyncRelayCommand(
                DownloadAsync,
                CanDownload,
                exception => ReportError("start the download", exception));
            CancelCommand = new RelayCommand(_ => RequestClose());
        }

        public ObservableCollection<TorrentFileSelectionViewModel> Files { get; private set; }

        public RelayCommand BrowseCommand { get; private set; }
        public RelayCommand SelectAllCommand { get; private set; }
        public RelayCommand SelectNoneCommand { get; private set; }
        public AsyncRelayCommand RetryCommand { get; private set; }
        public AsyncRelayCommand DownloadCommand { get; private set; }
        public RelayCommand CancelCommand { get; private set; }

        public event EventHandler<TorrentStartedEventArgs> Started;
        public event EventHandler CloseRequested;

        /// <summary>
        /// Set by the composition root. Opens the in-window install setup card
        /// before the download starts and returns the confirmed choices, or
        /// null when the user cancels.
        /// </summary>
        public Func<InstallSetupRequest, Task<InstallSetupResult>> InstallSetupProvider { get; set; }

        /// <summary>
        /// Read-only summary of the install mode chosen in Settings. New
        /// downloads capture this mode when they start; there is no per-download
        /// switch here.
        /// </summary>
        public string InstallModeTitle
        {
            get { return _preferences.AutoInstallAfterDownload ? "Auto installation is on" : "Auto installation is off"; }
        }

        public string InstallModeHint
        {
            get
            {
                return _preferences.AutoInstallAfterDownload
                    ? "When you press Download, GameDrop asks for the install folder, runtimes and UAC consent. The installation then starts as soon as the download finishes."
                    : "When this download finishes it stays in Downloaded files. Open that tab and press Install when you are ready. Turn on Auto installation in Settings › Auto installation.";
            }
        }

        public string MagnetUri
        {
            get { return _magnetUri; }
            private set { SetProperty(ref _magnetUri, value); }
        }

        /// <summary>True when the link being reviewed is a direct HTTP(S) download.</summary>
        public bool IsDirect
        {
            get { return _isDirect; }
            private set
            {
                if (SetProperty(ref _isDirect, value))
                {
                    OnPropertyChanged("DialogTitle");
                    OnPropertyChanged("LoadingTitle");
                    OnPropertyChanged("StartingNote");
                }
            }
        }

        public string DialogTitle
        {
            get { return _isDirect ? "add download" : "add torrent"; }
        }

        public string LoadingTitle
        {
            get { return _isDirect ? "Reading the download link" : "Reading the magnet link"; }
        }

        public string StartingNote
        {
            get
            {
                return _isDirect
                    ? "GameDrop opens the connection to the server and writes the file straight to your download folder."
                    : "This can take a moment while GameDrop checks the files already on disk and says hello to the swarm.";
            }
        }

        public string Name
        {
            get { return _name; }
            private set { SetProperty(ref _name, value); }
        }

        public string SavePath
        {
            get { return _savePath; }
            set
            {
                if (SetProperty(ref _savePath, value))
                {
                    OnPropertyChanged("CanDownload");
                    if (DownloadCommand != null)
                    {
                        DownloadCommand.RaiseCanExecuteChanged();
                    }
                }
            }
        }

        public bool IsLoading
        {
            get { return _isLoading; }
            private set
            {
                if (SetProperty(ref _isLoading, value))
                {
                    if (value)
                    {
                        _loadingLineIndex = 0;
                        LoadingStatus = IsDirect ? DirectLoadingLines[0] : LoadingLines[0];
                        LoadingDetail = DefaultLoadingDetail;
                        _loadingTicker.Start();
                    }
                    else
                    {
                        _loadingTicker.Stop();
                    }

                    OnPropertyChanged("IsBusy");
                    OnPropertyChanged("ShowLoading");
                    OnPropertyChanged("ShowPreview");
                    OnPropertyChanged("ShowError");
                    OnPropertyChanged("ShowInlineError");
                    OnPropertyChanged("CanClose");
                    RaiseCommandStates();
                }
            }
        }

        public bool IsStarting
        {
            get { return _isStarting; }
            private set
            {
                if (SetProperty(ref _isStarting, value))
                {
                    if (value)
                    {
                        _startingLineIndex = 0;
                        StartingStatus = IsDirect ? DirectStartingLines[0] : StartingLines[0];
                        _startingTicker.Start();
                    }
                    else
                    {
                        _startingTicker.Stop();
                    }

                    OnPropertyChanged("IsBusy");
                    OnPropertyChanged("CanClose");
                    OnPropertyChanged("DownloadButtonText");
                    OnPropertyChanged("ShowInlineError");
                    RaiseCommandStates();
                }
            }
        }

        public bool IsBusy
        {
            get { return IsLoading || IsStarting; }
        }

        public bool HasPreview
        {
            get { return _preview != null; }
        }

        public bool HasError
        {
            get { return !string.IsNullOrWhiteSpace(ErrorMessage); }
        }

        public bool ShowLoading
        {
            get { return IsLoading && !HasError; }
        }

        public bool ShowPreview
        {
            get { return HasPreview && !IsLoading; }
        }

        public bool ShowError
        {
            get { return HasError && !HasPreview; }
        }

        public bool CanClose
        {
            get { return !IsStarting; }
        }

        public string LoadingStatus
        {
            get { return _loadingStatus; }
            private set { SetProperty(ref _loadingStatus, value); }
        }

        public string ErrorMessage
        {
            get { return _errorMessage; }
            private set
            {
                if (SetProperty(ref _errorMessage, value))
                {
                    OnPropertyChanged("HasError");
                    OnPropertyChanged("ShowLoading");
                    OnPropertyChanged("ShowError");
                    OnPropertyChanged("ShowInlineError");
                    RaiseCommandStates();
                }
            }
        }

        public string InfoHash
        {
            get { return _infoHash; }
            private set { SetProperty(ref _infoHash, value); }
        }

        public string SizeText
        {
            get { return _sizeText; }
            private set { SetProperty(ref _sizeText, value); }
        }

        public string FileCountText
        {
            get { return _fileCountText; }
            private set { SetProperty(ref _fileCountText, value); }
        }

        public string TrackerText
        {
            get { return _trackerText; }
            private set { SetProperty(ref _trackerText, value); }
        }

        public string Comment
        {
            get { return _comment; }
            private set { SetProperty(ref _comment, value); }
        }

        public string SelectedSummary
        {
            get { return _selectedSummary; }
            private set { SetProperty(ref _selectedSummary, value); }
        }

        public string LoadingDetail
        {
            get { return _loadingDetail; }
            private set { SetProperty(ref _loadingDetail, value); }
        }

        public string StartingStatus
        {
            get { return _startingStatus; }
            private set { SetProperty(ref _startingStatus, value); }
        }

        public string ErrorTitle
        {
            get { return _errorTitle; }
            private set { SetProperty(ref _errorTitle, value); }
        }

        public bool CanRetry
        {
            get { return _canRetry; }
            private set
            {
                if (SetProperty(ref _canRetry, value))
                {
                    RaiseCommandStates();
                }
            }
        }

        public bool ShowInlineError
        {
            get { return HasError && HasPreview; }
        }

        public string DownloadButtonText
        {
            get { return IsStarting ? "Starting…" : "Download"; }
        }

        /// <summary>
        /// Starts a fresh metadata lookup. Any previous lookup is cancelled so
        /// two fast magnet clicks cannot race into the same dialog.
        /// </summary>
        public async Task LoadAsync(string magnetUri)
        {
            if (string.IsNullOrWhiteSpace(magnetUri))
            {
                return;
            }

            var trimmed = magnetUri.Trim().Trim('"', '\'');
            string normalizedLink;
            bool isDirect;
            if (!DownloadLinkHelper.TryNormalize(trimmed, out normalizedLink, out isDirect))
            {
                normalizedLink = trimmed;
                isDirect = DownloadLinkHelper.IsHttpUrl(trimmed);
            }

            if (IsLoading
                && string.Equals(MagnetUri, normalizedLink, StringComparison.OrdinalIgnoreCase))
            {
                // Windows can deliver the same link twice when the app is
                // launched or the link is double-clicked. Restarting the lookup
                // would cancel the first one and race its temporary metadata
                // manager, so let the original request finish.
                _logger.Info(
                    "Downloads",
                    "Ignoring a duplicate request for a link that is already loading.");
                return;
            }

            CancelPendingLoad();
            var generation = ++_generation;
            var cancellation = new CancellationTokenSource();
            _loadCancellation = cancellation;

            IsDirect = isDirect;
            MagnetUri = normalizedLink;
            Name = isDirect ? "Direct download" : "Magnet link";
            SavePath = ResolveDefaultDownloadFolder();
            _preview = null;
            Files.Clear();
            InfoHash = string.Empty;
            SizeText = string.Empty;
            FileCountText = string.Empty;
            TrackerText = string.Empty;
            Comment = string.Empty;
            SelectedSummary = string.Empty;
            ErrorMessage = null;
            ErrorTitle = isDirect
                ? "This download link could not be read"
                : "This torrent could not be read";
            CanRetry = true;
            LoadingDetail = isDirect
                ? "GameDrop is asking the server for the file name and size."
                : DefaultLoadingDetail;

            if (isDirect && _directService == null)
            {
                IsLoading = false;
                ErrorMessage = "Direct downloads are not available in this session.";
                OnPropertyChanged("HasPreview");
                OnPropertyChanged("ShowPreview");
                OnPropertyChanged("ShowInlineError");
                RaiseCommandStates();
                if (ReferenceEquals(_loadCancellation, cancellation))
                {
                    _loadCancellation = null;
                }

                cancellation.Dispose();
                return;
            }

            IsLoading = true;
            OnPropertyChanged("HasPreview");
            OnPropertyChanged("ShowPreview");
            OnPropertyChanged("ShowInlineError");
            RaiseCommandStates();

            var loadTask = isDirect
                ? _directService.LoadPreviewAsync(MagnetUri, cancellation.Token)
                : _downloadService.LoadPreviewAsync(MagnetUri, cancellation.Token);
            try
            {
                var slowNotice = Task.Delay(TimeSpan.FromSeconds(14), cancellation.Token);
                var first = await Task.WhenAny(loadTask, slowNotice);
                if (ReferenceEquals(first, slowNotice)
                    && !cancellation.IsCancellationRequested
                    && generation == _generation)
                {
                    LoadingDetail = IsDirect
                        ? "Still waiting for the server to answer…"
                        : SlowLoadingDetail;
                }

                var preview = await loadTask;
                if (generation != _generation || cancellation.IsCancellationRequested)
                {
                    return;
                }

                ApplyPreview(preview);
            }
            catch (OperationCanceledException)
            {
                // The dialog was closed or replaced by a newer magnet.
            }
            catch (Exception exception)
            {
                if (generation == _generation)
                {
                    _logger.Warn(
                        "Downloads",
                        IsDirect
                            ? "The direct download link could not be resolved."
                            : "Magnet metadata could not be resolved.",
                        exception);
                    var torrentException = exception as TorrentException;
                    if (!IsDirect
                        && torrentException != null
                        && torrentException.Message.IndexOf(
                            "already in your downloads",
                            StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        ErrorTitle = "Already in your downloads";
                        ErrorMessage = torrentException.Message;
                        CanRetry = false;
                    }
                    else if (!IsDirect
                        && torrentException != null
                        && torrentException.Message.IndexOf(
                            "already been registered",
                            StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        ErrorTitle = "This torrent is still being added";
                        ErrorMessage = "Give it a few seconds, then try again.";
                        CanRetry = true;
                    }
                    else
                    {
                        ErrorTitle = IsDirect
                            ? "This download link could not be read"
                            : "This torrent could not be read";
                        ErrorMessage = torrentException != null
                            ? torrentException.Message
                            : (IsDirect
                                ? "The download link could not be resolved. Check the log for details."
                                : "The torrent details could not be loaded. Check the log for details.");
                        CanRetry = true;
                    }
                }
            }
            finally
            {
                if (ReferenceEquals(_loadCancellation, cancellation))
                {
                    _loadCancellation = null;
                    IsLoading = false;
                }

                cancellation.Dispose();
            }
        }

        private void ApplyPreview(TorrentPreview preview)
        {
            _preview = preview;
            IsDirect = preview.IsDirect;
            Name = preview.Name;
            InfoHash = preview.IsDirect ? string.Empty : (preview.InfoHash ?? string.Empty);
            SizeText = preview.IsDirect && !preview.SizeKnown
                ? "Size unknown"
                : Formatters.Bytes(preview.Size);
            FileCountText = preview.Files.Count + (preview.Files.Count == 1 ? " file" : " files");
            TrackerText = preview.IsDirect
                ? "Direct HTTP download"
                : (preview.Trackers.Count == 0
                    ? "DHT and peer exchange"
                    : preview.Trackers.Count + (preview.Trackers.Count == 1 ? " tracker" : " trackers"));
            Comment = preview.IsDirect ? null : preview.Comment;

            _updatingSelection = true;
            try
            {
                Files.Clear();
                foreach (var file in preview.Files)
                {
                    Files.Add(new TorrentFileSelectionViewModel(file, OnFileSelectionChanged, preview.IsDirect));
                }
            }
            finally
            {
                _updatingSelection = false;
            }

            IsLoading = false;
            OnPropertyChanged("HasPreview");
            OnPropertyChanged("ShowPreview");
            OnPropertyChanged("ShowInlineError");
            UpdateSelectionSummary();
            RaiseCommandStates();
        }

        private void OnFileSelectionChanged()
        {
            if (_updatingSelection)
            {
                return;
            }

            UpdateSelectionSummary();
            RaiseCommandStates();
        }

        private void UpdateSelectionSummary()
        {
            var count = 0;
            var size = 0L;
            foreach (var file in Files)
            {
                if (file.IsSelected)
                {
                    count++;
                    size += file.Size;
                }
            }

            if (count == 0)
            {
                SelectedSummary = "No files selected";
            }
            else if (_isDirect)
            {
                var known = _preview != null && _preview.SizeKnown && size > 0;
                SelectedSummary = count + (count == 1 ? " file selected  ·  " : " files selected  ·  ")
                    + (known ? Formatters.Bytes(size) : "size unknown");
            }
            else
            {
                SelectedSummary = count + " of " + Files.Count + " files selected  ·  " + Formatters.Bytes(size);
            }

            RaiseCommandStates();
        }

        private void SetAllSelected(bool selected)
        {
            _updatingSelection = true;
            try
            {
                foreach (var file in Files)
                {
                    file.IsSelected = selected;
                }
            }
            finally
            {
                _updatingSelection = false;
            }

            UpdateSelectionSummary();
            RaiseCommandStates();
        }

        private void Browse()
        {
            var picked = _dialogs.PickFolder(
                "Choose download folder",
                IsDirect
                    ? "The selected file is saved in this folder."
                    : "The selected torrent files are saved in this folder.",
                SavePath);
            if (!string.IsNullOrWhiteSpace(picked))
            {
                SavePath = picked;
            }
        }

        private async Task DownloadAsync()
        {
            if (_preview == null || IsStarting)
            {
                return;
            }

            var selected = Files
                .Where(file => file.IsSelected)
                .Select(file => file.Path)
                .ToList();
            if (selected.Count == 0)
            {
                ErrorMessage = "Select at least one file to download.";
                return;
            }

            if (string.IsNullOrWhiteSpace(SavePath))
            {
                ErrorMessage = "Choose a folder for the downloaded files.";
                return;
            }

            InstallOptions installOptions = null;
            if (_preferences.AutoInstallAfterDownload)
            {
                var provider = InstallSetupProvider;
                if (provider == null)
                {
                    ErrorMessage = "The install setup card is unavailable.";
                    return;
                }

                var fitGirlHint = GameInstallerDetector.IsFitGirlPreview(Name, selected);
                var engineAvailable = InstallEngine.IsAvailable;
                var request = new InstallSetupRequest
                {
                    Title = Name,
                    DownloadFolder = SavePath,
                    DefaultInstallPath = InstallPathHelper.BuildDefaultInstallPath(Name, SavePath),
                    IsBeforeDownload = true,
                    IsFitGirl = fitGirlHint,
                    UseEngine = engineAvailable,
                    ShowComponentChoices = !(fitGirlHint && engineAvailable),
                    LegacyAutoRedist = false,
                    ConfirmText = "Download and install",
                    AllowVisualCpp = true,
                    AllowDirectX = true,
                    AllowRuntimes = true
                };

                InstallSetupResult setup;
                try
                {
                    setup = await provider(request);
                }
                catch (Exception exception)
                {
                    ReportError("open the install setup", exception);
                    return;
                }

                if (setup == null)
                {
                    return;
                }

                installOptions = new InstallOptions
                {
                    AutoInstall = true,
                    InstallPath = setup.InstallPath,
                    AllowVisualCpp = setup.AllowVisualCpp,
                    AllowDirectX = setup.AllowDirectX,
                    AllowRuntimes = setup.AllowRuntimes,
                    UacAcknowledged = setup.UacAcknowledged
                };
            }

            IsStarting = true;
            ErrorMessage = null;
            try
            {
                IQueueDownload download;
                if (_preview.IsDirect)
                {
                    if (_directService == null)
                    {
                        throw new TorrentException("Direct downloads are not available in this session.");
                    }

                    var fileName = string.IsNullOrWhiteSpace(_preview.FileName)
                        ? _preview.Name
                        : _preview.FileName;
                    var startPaused = !DownloadSchedule.IsAllowed(_preferences, _clock());
                    download = await _directService.StartAsync(
                        _preview,
                        SavePath,
                        fileName,
                        startPaused);
                }
                else
                {
                    download = await _downloadService.StartAsync(
                        _preview,
                        SavePath,
                        selected);
                }

                IsStarting = false;
                var handler = Started;
                if (handler != null)
                {
                    handler(this, new TorrentStartedEventArgs(download, installOptions));
                }
            }
            catch (Exception exception)
            {
                _logger.Error("Downloads", "The download could not be started.", exception);
                ErrorMessage = DescribeStartError(exception);
                _notifications.Show(
                    "The download could not be started.",
                    NotificationKind.Error);
            }
            finally
            {
                IsStarting = false;
                RaiseCommandStates();
            }
        }

        private async Task RetryAsync()
        {
            if (string.IsNullOrWhiteSpace(MagnetUri))
            {
                return;
            }

            await LoadAsync(MagnetUri);
        }

        private bool CanDownload()
        {
            return _preview != null
                && !IsLoading
                && !IsStarting
                && Files.Any(file => file.IsSelected)
                && !string.IsNullOrWhiteSpace(SavePath);
        }

        public void RequestClose()
        {
            if (IsStarting)
            {
                return;
            }

            CancelPendingLoad();
            _generation++;
            IsLoading = false;
            var handler = CloseRequested;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
        }

        private void CancelPendingLoad()
        {
            if (_loadCancellation == null)
            {
                return;
            }

            try
            {
                _loadCancellation.Cancel();
            }
            catch
            {
                // The lookup may have completed between the check and cancel.
            }

            _loadCancellation = null;
        }

        private void RaiseCommandStates()
        {
            DownloadCommand.RaiseCanExecuteChanged();
            RetryCommand.RaiseCanExecuteChanged();
        }

        private void ReportError(string action, Exception exception)
        {
            _logger.Error("Downloads", "Could not " + action + ".", exception);
            ErrorMessage = DescribeStartError(exception);
        }

        private static string DescribeStartError(Exception exception)
        {
            var torrentException = exception as TorrentException;
            if (torrentException != null)
            {
                if (torrentException.Message.IndexOf(
                        "already been registered",
                        StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return "This torrent is already in your downloads. Open GameDrop to manage it.";
                }

                return torrentException.Message;
            }

            return "The download could not be started. Check the log for details.";
        }

        private static string NextLine(string[] lines, ref int index)
        {
            index = (index + 1) % lines.Length;
            return lines[index];
        }

        private void RaiseInstallModeState()
        {
            OnPropertyChanged("InstallModeTitle");
            OnPropertyChanged("InstallModeHint");
        }

        private string ResolveDefaultDownloadFolder()
        {
            try
            {
                var folder = DownloadFolderResolver.Resolve(_preferences);
                return string.IsNullOrWhiteSpace(folder) ? string.Empty : folder;
            }
            catch (Exception exception)
            {
                _logger.Warn("Downloads", "The default download folder could not be resolved.", exception);
                return string.Empty;
            }
        }
    }
}
