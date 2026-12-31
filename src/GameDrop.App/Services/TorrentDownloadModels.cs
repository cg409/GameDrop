using System;
using System.Collections.Generic;
using System.Linq;
using MonoTorrent;
using MonoTorrent.Client;

namespace GameDrop.App.Services
{
    public enum TorrentTransferState
    {
        Starting = 0,
        Downloading,
        Paused,
        Verifying,
        Completed,
        Failed,
        Stopped,
        Scheduled
    }

    /// <summary>
    /// One file inside a resolved torrent. Path is the torrent-relative path
    /// used by MonoTorrent; DisplayPath is the Windows-friendly form shown in
    /// the selection list.
    /// </summary>
    public sealed class TorrentPreviewFile
    {
        public string Path { get; set; }
        public string DisplayPath { get; set; }
        public string Name { get; set; }
        public string Directory { get; set; }
        public long Size { get; set; }
        public bool SizeKnown { get; set; } = true;
    }

    /// <summary>
    /// Metadata resolved from a magnet link or a direct HTTP(S) link, before
    /// anything is written to disk.
    /// </summary>
    public sealed class TorrentPreview
    {
        internal Torrent Torrent { get; set; }

        public string MagnetUri { get; set; }

        /// <summary>
        /// Original HTTP(S) URL for direct downloads; null for torrents.
        /// </summary>
        public string SourceUrl { get; set; }

        public string Name { get; set; }
        public long Size { get; set; }
        public string InfoHash { get; set; }
        public string Comment { get; set; }
        public IList<string> Trackers { get; set; }
        public IList<TorrentPreviewFile> Files { get; set; }

        /// <summary>True when this preview describes a direct HTTP(S) download.</summary>
        public bool IsDirect { get; set; }

        /// <summary>
        /// False for direct downloads whose server did not report a length.
        /// </summary>
        public bool SizeKnown { get; set; } = true;

        /// <summary>Suggested file name for a direct download.</summary>
        public string FileName { get; set; }

        public TorrentPreview()
        {
            Trackers = new List<string>();
            Files = new List<TorrentPreviewFile>();
        }
    }

    /// <summary>
    /// The queue-facing view of one live download, shared by torrent and direct
    /// HTTP(S) transfers. The row only reads these properties and a stats
    /// snapshot, so it never touches an engine directly.
    /// </summary>
    public interface IQueueDownload
    {
        /// <summary>Original source link: a magnet URI or an HTTP(S) URL.</summary>
        string MagnetUri { get; }
        string Name { get; }
        string InfoHash { get; }
        string SavePath { get; }
        string Comment { get; }
        long TotalSize { get; }
        long SelectedSize { get; }
        int FileCount { get; }
        int SelectedFileCount { get; }
        IList<string> SelectedPaths { get; }
        DateTimeOffset AddedAt { get; }
        IList<string> Trackers { get; }
        bool IsDirect { get; }

        /// <summary>Final saved file for a direct download; null for torrents.</summary>
        string OutputFilePath { get; }

        TorrentPreview Preview { get; }
        TorrentStats GetStats();
    }

    public sealed class TorrentFileProgress
    {
        public string Path { get; set; }
        public long Length { get; set; }
        public double Progress { get; set; }
        public bool Included { get; set; }
    }

    /// <summary>
    /// A point-in-time read of a live torrent manager. The view models only
    /// consume this snapshot so the MonoTorrent objects never leak into the UI.
    /// </summary>
    public sealed class TorrentStats
    {
        public TorrentTransferState State { get; set; }
        public double Progress { get; set; }
        public long DownloadRate { get; set; }
        public long UploadRate { get; set; }
        public long DownloadedBytes { get; set; }
        public long UploadedBytes { get; set; }
        public int Peers { get; set; }
        public int Seeds { get; set; }
        public int Leeches { get; set; }
        public int Connections { get; set; }
        public int UploadingTo { get; set; }
        public bool IsComplete { get; set; }
        public string Error { get; set; }
        public IList<TorrentFileProgress> Files { get; set; }

        public TorrentStats()
        {
            Files = new List<TorrentFileProgress>();
        }
    }

    /// <summary>
    /// The app-side handle for one torrent registered with the embedded engine.
    /// It keeps the magnet URI and selection because MonoTorrent managers added
    /// from resolved metadata no longer carry the original magnet link.
    /// </summary>
    public sealed class TorrentDownload : IQueueDownload
    {
        internal TorrentDownload(
            TorrentManager manager,
            TorrentPreview preview,
            string savePath,
            IList<string> selectedPaths)
        {
            Manager = manager ?? throw new ArgumentNullException(nameof(manager));
            Preview = preview ?? throw new ArgumentNullException(nameof(preview));

            SavePath = savePath;
            MagnetUri = preview.MagnetUri;
            Name = string.IsNullOrWhiteSpace(preview.Name) ? "Torrent download" : preview.Name;
            InfoHash = preview.InfoHash;
            TotalSize = preview.Size;
            Comment = preview.Comment;
            Trackers = preview.Trackers == null
                ? new List<string>()
                : preview.Trackers.ToList();
            AddedAt = DateTimeOffset.Now;

            var selected = new HashSet<string>(
                selectedPaths ?? new string[0],
                StringComparer.OrdinalIgnoreCase);
            SelectedFileCount = 0;
            SelectedSize = 0;
            var selectedList = new List<string>();
            foreach (var file in preview.Files)
            {
                if (selected.Contains(file.Path))
                {
                    SelectedFileCount++;
                    SelectedSize += file.Size;
                    selectedList.Add(file.Path);
                }
            }

            SelectedPaths = selectedList;
        }

        internal TorrentManager Manager { get; private set; }
        public TorrentPreview Preview { get; private set; }

        public bool IsDirect { get { return false; } }
        public string OutputFilePath { get { return null; } }
        public string MagnetUri { get; private set; }
        public string Name { get; private set; }
        public string InfoHash { get; private set; }
        public string SavePath { get; private set; }
        public string Comment { get; private set; }
        public long TotalSize { get; private set; }
        public long SelectedSize { get; private set; }
        public int SelectedFileCount { get; private set; }
        public IList<string> SelectedPaths { get; private set; }
        public int FileCount { get { return Preview.Files.Count; } }
        public DateTimeOffset AddedAt { get; private set; }
        public IList<string> Trackers { get; private set; }

        private readonly object _rateGate = new object();
        private long _lastPayloadBytes;
        private DateTime _lastPayloadSampleUtc;
        private long _payloadRate;
        private volatile bool _parkedPaused;

        /// <summary>
        /// True while the manager is deliberately left in MonoTorrent's initial
        /// Stopped state because the user had paused this download. Starting a
        /// manager cannot be cancelled reliably (PauseAsync is ignored during
        /// the start transition and the start continuation can later resume the
        /// transfer anyway), so a paused restore never starts the manager at
        /// all. The UI reports it as paused and ResumeAsync starts it on demand.
        /// </summary>
        internal bool ParkedPaused
        {
            get { return _parkedPaused; }
            set { _parkedPaused = value; }
        }

        public TorrentStats GetStats()
        {
            var stats = new TorrentStats();
            var manager = Manager;

            TorrentTransferState state;
            switch (manager.State)
            {
                case TorrentState.Downloading:
                    state = TorrentTransferState.Downloading;
                    break;
                case TorrentState.Paused:
                case TorrentState.HashingPaused:
                    state = TorrentTransferState.Paused;
                    break;
                case TorrentState.Hashing:
                case TorrentState.FetchingHashes:
                    state = TorrentTransferState.Verifying;
                    break;
                case TorrentState.Starting:
                case TorrentState.Stopping:
                case TorrentState.Metadata:
                    state = TorrentTransferState.Starting;
                    break;
                case TorrentState.Seeding:
                    state = TorrentTransferState.Completed;
                    break;
                case TorrentState.Stopped:
                    state = _parkedPaused
                        ? TorrentTransferState.Paused
                        : TorrentTransferState.Stopped;
                    break;
                case TorrentState.Error:
                    state = TorrentTransferState.Failed;
                    break;
                default:
                    // Never assume an unknown engine state means data is
                    // flowing; an unknown transient state is shown as starting.
                    state = TorrentTransferState.Starting;
                    break;
            }

            var progress = manager.HasMetadata ? manager.PartialProgress : 0d;
            if (double.IsNaN(progress) || double.IsInfinity(progress))
            {
                progress = 0d;
            }

            progress = Math.Max(0d, Math.Min(100d, progress));
            var complete = state != TorrentTransferState.Failed
                && state != TorrentTransferState.Verifying
                && progress >= 99.999d;
            if (complete)
            {
                progress = 100d;
                state = TorrentTransferState.Completed;
            }

            stats.State = state;
            stats.Progress = progress;
            stats.IsComplete = complete;
            // MonoTorrent's speed monitor keeps reporting the last sampled rate
            // while a torrent is paused, so a stalled transfer would otherwise
            // keep showing its old speed forever.
            var transferIdle = state == TorrentTransferState.Paused
                || state == TorrentTransferState.Stopped
                || state == TorrentTransferState.Failed
                || state == TorrentTransferState.Completed;
            if (transferIdle)
            {
                ResetPayloadRate();
                stats.DownloadRate = 0;
            }
            else
            {
                // MonoTorrent's DownloadRate includes handshake and keep-alive
                // traffic. On a stalled swarm that can be a few KB/s while no
                // piece data arrives, which turns into a misleading multi-month
                // ETA. Measure actual piece payload instead.
                stats.DownloadRate = SamplePayloadRate(manager);
            }

            stats.UploadRate = transferIdle ? 0 : Math.Max(0, manager.Monitor.UploadRate);
            stats.DownloadedBytes = complete
                ? SelectedSize
                : (long)Math.Round(SelectedSize * (progress / 100d));
            stats.UploadedBytes = Math.Max(0, manager.Monitor.DataBytesSent);
            stats.Seeds = Math.Max(0, manager.Peers == null ? 0 : manager.Peers.Seeds);
            stats.Leeches = Math.Max(0, manager.Peers == null ? 0 : manager.Peers.Leechs);
            var available = manager.Peers == null ? 0 : manager.Peers.Available;
            stats.Connections = Math.Max(0, manager.OpenConnections);
            stats.Peers = Math.Max(stats.Seeds + stats.Leeches + available, stats.Connections);
            stats.UploadingTo = Math.Max(0, manager.UploadingTo);

            if (manager.Error != null)
            {
                stats.Error = manager.Error.Exception != null
                    ? manager.Error.Exception.Message
                    : "The download stopped with an error.";
            }

            foreach (var file in manager.Files)
            {
                var fileProgress = 0d;
                try
                {
                    fileProgress = file.BitField.PercentComplete;
                }
                catch
                {
                    // A file bitfield is not available until the manager has
                    // metadata. The surrounding stats are still useful.
                }

                stats.Files.Add(new TorrentFileProgress
                {
                    Path = file.Path,
                    Length = file.Length,
                    Progress = Math.Max(0d, Math.Min(100d, fileProgress)),
                    Included = file.Priority != Priority.DoNotDownload
                });
            }

            return stats;
        }

        private long SamplePayloadRate(TorrentManager manager)
        {
            var now = DateTime.UtcNow;
            var payloadBytes = Math.Max(0, manager.Monitor.DataBytesReceived);

            lock (_rateGate)
            {
                if (_lastPayloadSampleUtc == default(DateTime))
                {
                    _lastPayloadSampleUtc = now;
                    _lastPayloadBytes = payloadBytes;
                    _payloadRate = 0;
                    return 0;
                }

                var elapsed = (now - _lastPayloadSampleUtc).TotalSeconds;
                if (elapsed < 0.25)
                {
                    return _payloadRate;
                }

                var delta = payloadBytes - _lastPayloadBytes;
                if (delta < 0)
                {
                    // The monitor is reset when a torrent is restarted.
                    delta = 0;
                }

                var instant = (long)Math.Round(delta / elapsed);
                if (_payloadRate <= 0)
                {
                    _payloadRate = instant;
                }
                else
                {
                    // Mirror MonoTorrent's 12-second window so the ETA does not
                    // jump around while individual pieces are being verified.
                    var alpha = Math.Min(1d, elapsed / 12d);
                    _payloadRate = (long)Math.Round(
                        _payloadRate + alpha * (instant - _payloadRate));
                }

                _lastPayloadBytes = payloadBytes;
                _lastPayloadSampleUtc = now;
                return Math.Max(0, _payloadRate);
            }
        }

        private void ResetPayloadRate()
        {
            lock (_rateGate)
            {
                _lastPayloadBytes = 0;
                _lastPayloadSampleUtc = default(DateTime);
                _payloadRate = 0;
            }
        }
    }
}
