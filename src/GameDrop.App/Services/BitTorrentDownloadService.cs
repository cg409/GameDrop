using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using GameDrop.App.Infrastructure;
using MonoTorrent;
using MonoTorrent.Client;
using MonoTorrent.Logging;

namespace GameDrop.App.Services
{
    /// <summary>
    /// Owns the in-process BitTorrent engine. The engine is created lazily so a
    /// normal offline session never opens a port, contacts a tracker or starts
    /// DHT. Everything is torn down when the app exits.
    /// </summary>
    public sealed class BitTorrentDownloadService : IDisposable
    {
        private readonly IAppLogger _logger;
        private readonly string _cacheDirectory;
        private readonly object _gate = new object();
        private readonly object _metadataGatesLock = new object();
        private readonly Dictionary<string, SemaphoreSlim> _metadataGates =
            new Dictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
        // Reliable public trackers used as a safety net for public torrents.
        // Repack .torrent files often lump every tracker into a single announce
        // tier. MonoTorrent only announces to one tracker per tier, so one dead
        // or empty tracker can hide the entire swarm. These are added as their
        // own tiers, alongside every tracker the torrent already carries.
        private static readonly string[] ExtraPublicTrackers =
        {
            "udp://tracker.opentrackr.org:1337/announce",
            "udp://tracker.torrent.eu.org:451/announce",
            "udp://tracker.fnix.net:6969/announce",
            "udp://evan.im:6969/announce",
            "udp://martin-gebhardt.eu:25/announce",
            "udp://opentor.net:6969/announce",
            "udp://tracker.qu.ax:6969/announce",
            "udp://open.stealth.si:80/announce"
        };

        private ClientEngine _engine;
        private bool _disposed;

        public BitTorrentDownloadService(string cacheDirectory, IAppLogger logger)
        {
            if (string.IsNullOrWhiteSpace(cacheDirectory))
            {
                throw new ArgumentException("A cache directory is required.", nameof(cacheDirectory));
            }

            _cacheDirectory = cacheDirectory;
            _logger = logger ?? NullAppLogger.Instance;
        }

        public bool IsEngineRunning
        {
            get
            {
                lock (_gate)
                {
                    return _engine != null && !_disposed;
                }
            }
        }

        /// <summary>
        /// Resolves the torrent metadata for a magnet link. Nothing is written
        /// to the destination folder until <see cref="StartAsync"/> is called.
        /// </summary>
        public async Task<TorrentPreview> LoadPreviewAsync(
            string magnetUri,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(magnetUri))
            {
                throw new ArgumentException("A magnet link is required.", nameof(magnetUri));
            }

            MagnetLink magnet;
            if (!MagnetLink.TryParse(magnetUri.Trim(), out magnet))
            {
                throw new TorrentException("That magnet link is not valid.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var engine = EnsureEngine();
            var infoHash = magnet.InfoHashes.V1OrV2.ToHex();

            // MonoTorrent registers a temporary manager while it fetches the
            // metadata. Two overlapping lookups for the same info hash make the
            // second one fail with "A manager for this torrent has already been
            // registered", which is the intermittent error users see when a
            // magnet is clicked twice or retried too quickly. Serialize lookups
            // per info hash so the second request waits for the first cleanup.
            var metadataGate = GetMetadataGate(infoHash);
            await metadataGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ThrowIfAlreadyDownloading(engine, magnet);

                // Magnet metadata is cached by the engine after the first successful
                // lookup. Read that cache first so opening the same magnet again does
                // not sit in "Reading the magnet link" waiting for peers.
                var torrent = TryLoadCachedMetadata(engine, magnet);
                if (torrent != null)
                {
                    _logger.Info("Downloads", "Loaded cached metadata for magnet " + infoHash + ".");
                }
                else
                {
                    _logger.Info("Downloads", "Resolving metadata for magnet " + infoHash + ".");
                    torrent = await DownloadMetadataAsync(engine, magnet, cancellationToken)
                        .ConfigureAwait(false);
                }

                var preview = new TorrentPreview
                {
                    Torrent = torrent,
                    MagnetUri = magnetUri.Trim(),
                    Name = !string.IsNullOrWhiteSpace(torrent.Name)
                        ? torrent.Name
                        : !string.IsNullOrWhiteSpace(magnet.Name)
                            ? magnet.Name
                            : "Torrent " + torrent.InfoHashes.V1OrV2.ToHex().Substring(0, 12),
                    Size = torrent.Size,
                    InfoHash = torrent.InfoHashes.V1OrV2.ToHex(),
                    Comment = torrent.Comment
                };

                foreach (var file in torrent.Files)
                {
                    var windowsPath = file.Path.Replace('/', '\\');
                    var fileName = Path.GetFileName(windowsPath);
                    if (string.IsNullOrWhiteSpace(fileName))
                    {
                        fileName = windowsPath;
                    }

                    preview.Files.Add(new TorrentPreviewFile
                    {
                        Path = file.Path,
                        DisplayPath = windowsPath,
                        Name = fileName,
                        Directory = Path.GetDirectoryName(windowsPath) ?? string.Empty,
                        Size = file.Length
                    });
                }

                var trackers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var tier in torrent.AnnounceUrls)
                {
                    foreach (var tracker in tier)
                    {
                        if (!string.IsNullOrWhiteSpace(tracker))
                        {
                            trackers.Add(tracker);
                        }
                    }
                }

                foreach (var tracker in magnet.AnnounceUrls)
                {
                    if (!string.IsNullOrWhiteSpace(tracker))
                    {
                        trackers.Add(tracker);
                    }
                }

                preview.Trackers = trackers.ToList();
                _logger.Info(
                    "Downloads",
                    "Metadata resolved for '" + preview.Name + "' with " + preview.Files.Count + " files.");
                return preview;
            }
            finally
            {
                metadataGate.Release();
            }
        }

        private SemaphoreSlim GetMetadataGate(string infoHash)
        {
            lock (_metadataGatesLock)
            {
                SemaphoreSlim gate;
                if (!_metadataGates.TryGetValue(infoHash, out gate))
                {
                    gate = new SemaphoreSlim(1, 1);
                    _metadataGates[infoHash] = gate;
                }

                return gate;
            }
        }

        private void ThrowIfAlreadyDownloading(ClientEngine engine, MagnetLink magnet)
        {
            try
            {
                foreach (var manager in engine.Torrents)
                {
                    if (!IsSameInfoHash(manager.InfoHashes, magnet.InfoHashes))
                    {
                        continue;
                    }

                    _logger.Info(
                        "Downloads",
                        "Magnet " + magnet.InfoHashes.V1OrV2.ToHex()
                        + " is already in the download list.");
                    throw new TorrentException(
                        "This torrent is already in your downloads. Open GameDrop to manage it.");
                }
            }
            catch (TorrentException)
            {
                throw;
            }
            catch (Exception exception)
            {
                // The public manager list changes on MonoTorrent's main loop.
                // This is only a friendly shortcut; the duplicate manager guard
                // below still protects the actual lookup.
                _logger.Warn("Downloads", "The active download list could not be checked.", exception);
            }
        }

        private static bool IsSameInfoHash(InfoHashes left, InfoHashes right)
        {
            return left != null
                && right != null
                && left.V1OrV2 == right.V1OrV2;
        }

        private async Task<Torrent> DownloadMetadataAsync(
            ClientEngine engine,
            MagnetLink magnet,
            CancellationToken cancellationToken)
        {
            // A dead swarm must not leave the add dialog spinning forever.
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90)))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeout.Token))
            {
                ReadOnlyMemory<byte> metadata;
                try
                {
                    metadata = await DownloadMetadataWithRetryAsync(engine, magnet, linked.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (
                    timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    throw new TorrentException(
                        "No peers sent the torrent details within 90 seconds. "
                        + "The torrent may have no active seeds right now.");
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (metadata.IsEmpty)
                {
                    throw new TorrentException("No peers returned the torrent metadata.");
                }

                Torrent torrent;
                try
                {
                    torrent = Torrent.Load(metadata.Span);
                }
                catch (Exception exception)
                {
                    throw new TorrentException("The torrent metadata could not be read.", exception);
                }

                // DownloadMetadataAsync does not use the engine cache, so save the
                // result here and make the next click instant.
                TrySaveCachedMetadata(engine, magnet.InfoHashes, metadata);
                return torrent;
            }
        }

        private async Task<ReadOnlyMemory<byte>> DownloadMetadataWithRetryAsync(
            ClientEngine engine,
            MagnetLink magnet,
            CancellationToken cancellationToken)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (true)
            {
                try
                {
                    return await engine
                        .DownloadMetadataAsync(magnet, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (TorrentException exception) when (
                    IsAlreadyRegistered(exception) && DateTime.UtcNow < deadline)
                {
                    // A previous lookup (for example one cancelled by closing the
                    // dialog) may still be unregistering its temporary manager.
                    // Wait for it instead of surfacing a technical error.
                    _logger.Info(
                        "Downloads",
                        "Waiting for the previous metadata lookup to finish before retrying.");
                    await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private static bool IsAlreadyRegistered(Exception exception)
        {
            for (var current = exception; current != null; current = current.InnerException)
            {
                if (current.Message.IndexOf(
                        "already been registered",
                        StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private Torrent TryLoadCachedMetadata(ClientEngine engine, MagnetLink magnet)
        {
            var metadataPath = GetMetadataPath(engine, magnet.InfoHashes);
            if (!File.Exists(metadataPath))
            {
                return null;
            }

            try
            {
                Torrent cached;
                if (!Torrent.TryLoad(metadataPath, out cached) || cached == null)
                {
                    _logger.Warn(
                        "Downloads",
                        "Cached metadata at '" + metadataPath + "' could not be read; resolving it again.");
                    return null;
                }

                if (cached.InfoHashes.V1OrV2 != magnet.InfoHashes.V1OrV2)
                {
                    _logger.Warn(
                        "Downloads",
                        "Cached metadata at '" + metadataPath
                        + "' belongs to a different torrent; resolving it again.");
                    return null;
                }

                return cached;
            }
            catch (Exception exception)
            {
                _logger.Warn(
                    "Downloads",
                    "Cached metadata at '" + metadataPath + "' could not be read.",
                    exception);
                return null;
            }
        }

        private static string GetMetadataPath(ClientEngine engine, InfoHashes infoHashes)
        {
            return Path.Combine(
                engine.Settings.MetadataCacheDirectory,
                infoHashes.V1OrV2.ToHex() + ".torrent");
        }

        private void TrySaveCachedMetadata(
            ClientEngine engine,
            InfoHashes infoHashes,
            ReadOnlyMemory<byte> metadata)
        {
            try
            {
                var metadataPath = GetMetadataPath(engine, infoHashes);
                Directory.CreateDirectory(Path.GetDirectoryName(metadataPath));
                File.WriteAllBytes(metadataPath, metadata.Span.ToArray());
            }
            catch (Exception exception)
            {
                // Caching is an optimisation; the transfer can still continue.
                _logger.Warn("Downloads", "The torrent metadata could not be cached.", exception);
            }
        }

        /// <summary>
        /// Registers the resolved torrent, applies the selected file priorities
        /// and starts the transfer. The caller owns the returned handle.
        /// Pass <paramref name="startPaused"/> when restoring a download the
        /// user had paused; the manager is then left in its initial stopped
        /// state (with any fast-resume data already loaded) and reported as
        /// paused until the user resumes it.
        /// </summary>
        public async Task<TorrentDownload> StartAsync(
            TorrentPreview preview,
            string savePath,
            ICollection<string> selectedPaths,
            bool startPaused = false)
        {
            if (preview == null || preview.Torrent == null)
            {
                throw new ArgumentNullException(nameof(preview));
            }

            if (string.IsNullOrWhiteSpace(savePath))
            {
                throw new ArgumentException("A download folder is required.", nameof(savePath));
            }

            var selection = new HashSet<string>(
                selectedPaths ?? new string[0],
                StringComparer.OrdinalIgnoreCase);
            if (selection.Count == 0 || !preview.Files.Any(file => selection.Contains(file.Path)))
            {
                throw new InvalidOperationException("Select at least one file to download.");
            }

            savePath = Path.GetFullPath(savePath);
            EnsureSufficientFreeSpace(preview, selection, savePath);
            Directory.CreateDirectory(savePath);

            var engine = EnsureEngine();

            // Public swarms, especially older repacks, advertise a lot of peers
            // which are no longer reachable. Allow more simultaneous handshakes
            // and a wider connected-peer window so the transfer can settle on
            // the seeds which are actually alive instead of stalling on the
            // first handful returned by a tracker.
            var torrentSettings = new TorrentSettingsBuilder
            {
                AllowDht = true,
                AllowPeerExchange = true,
                MaximumConnections = 120,
                UploadSlots = 8
            }.ToSettings();

            TorrentManager manager;
            try
            {
                manager = await engine
                    .AddAsync(preview.Torrent, savePath, torrentSettings)
                    .ConfigureAwait(false);
            }
            catch (TorrentException exception) when (IsAlreadyRegistered(exception))
            {
                throw new TorrentException(
                    "This torrent is already in your downloads. Open GameDrop to manage it.",
                    exception);
            }

            manager.TorrentStateChanged += (sender, args) =>
            {
                try
                {
                    _logger.Info(
                        "Downloads",
                        "State of '" + preview.Name + "': "
                        + args.OldState + " -> " + args.NewState + ".");
                }
                catch
                {
                    // Diagnostics must never interfere with the engine loop.
                }
            };

            var parkedPaused = false;
            try
            {
                await ConfigureTrackersAsync(manager, preview).ConfigureAwait(false);

                var allSelected = preview.Files.All(file => selection.Contains(file.Path));
                if (!allSelected)
                {
                    foreach (var file in manager.Files)
                    {
                        var priority = selection.Contains(file.Path)
                            ? Priority.Normal
                            : Priority.DoNotDownload;
                        if (file.Priority != priority)
                        {
                            await manager
                                .SetFilePriorityAsync(file, priority)
                                .ConfigureAwait(false);
                        }
                    }
                }

                if (startPaused)
                {
                    // MonoTorrent cannot reliably cancel a start once it is in
                    // flight: PauseAsync is ignored while the manager is still
                    // starting, and the fire-and-forget start continuation can
                    // later put the manager into Downloading anyway (upstream
                    // issue #763). AddAsync has already loaded any fast-resume
                    // data, so leave the manager parked in its initial Stopped
                    // state. ResumeAsync starts it when the user asks for it.
                    parkedPaused = true;
                }
                else
                {
                    await manager.StartAsync().ConfigureAwait(false);
                }
            }
            catch
            {
                try
                {
                    // Keep the resolved metadata and fast-resume data so a retry
                    // can reuse the cache instead of asking the swarm again.
                    await engine
                        .RemoveAsync(manager, RemoveMode.KeepAllData)
                        .ConfigureAwait(false);
                }
                catch (Exception cleanupException)
                {
                    _logger.Warn(
                        "Downloads",
                        "A failed torrent could not be removed cleanly.",
                        cleanupException);
                }

                throw;
            }

            var download = new TorrentDownload(manager, preview, savePath, selection.ToList());
            download.ParkedPaused = parkedPaused;
            _logger.Info(
                "Downloads",
                (startPaused ? "Added paused '" : "Started '") + download.Name
                + "' in '" + savePath + "' with "
                + download.SelectedFileCount + " of " + download.FileCount + " files.");
            return download;
        }

        /// <summary>
        /// MonoTorrent treats every tracker in one announce tier as a mirror and
        /// only announces to one of them. When a .torrent puts all of its
        /// trackers into a single tier, one dead or empty tracker hides the rest
        /// of the swarm. Rebuild the list with one tracker per tier, including a
        /// small set of reliable public trackers for public torrents.
        /// </summary>
        private async Task ConfigureTrackersAsync(TorrentManager manager, TorrentPreview preview)
        {
            var trackerManager = manager.TrackerManager;
            if (trackerManager.Private)
            {
                _logger.Info(
                    "Downloads",
                    "Keeping the private tracker list for '" + preview.Name + "'.");
                return;
            }

            var trackerUrls = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var tier in preview.Torrent.AnnounceUrls)
            {
                foreach (var tracker in tier)
                {
                    AddTrackerUrl(trackerUrls, seen, tracker);
                }
            }

            foreach (var tracker in preview.Trackers ?? new List<string>())
            {
                AddTrackerUrl(trackerUrls, seen, tracker);
            }

            if (!preview.Torrent.IsPrivate)
            {
                foreach (var tracker in ExtraPublicTrackers)
                {
                    AddTrackerUrl(trackerUrls, seen, tracker);
                }
            }

            // Remove the existing tiers first. If a tier stays intact, only its
            // active tracker will ever be announced to.
            var existingTrackers = trackerManager.Tiers
                .SelectMany(tier => tier.Trackers)
                .ToList();
            foreach (var tracker in existingTrackers)
            {
                try
                {
                    await trackerManager
                        .RemoveTrackerAsync(tracker)
                        .ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _logger.Warn(
                        "Downloads",
                        "The tracker '" + tracker.Uri + "' could not be removed.",
                        exception);
                }
            }

            var added = 0;
            foreach (var trackerUrl in trackerUrls)
            {
                Uri trackerUri;
                if (!Uri.TryCreate(trackerUrl, UriKind.Absolute, out trackerUri))
                {
                    continue;
                }

                try
                {
                    // Each call creates a new single-tracker tier, so every URL
                    // gets its own announce attempt.
                    await trackerManager.AddTrackerAsync(trackerUri).ConfigureAwait(false);
                    added++;
                }
                catch (Exception exception)
                {
                    _logger.Warn(
                        "Downloads",
                        "The tracker '" + trackerUrl + "' could not be added.",
                        exception);
                }
            }

            _logger.Info(
                "Downloads",
                "Configured " + added + " tracker tier(s) for '" + preview.Name + "'.");
        }

        private static void AddTrackerUrl(
            ICollection<string> trackerUrls,
            ISet<string> seen,
            string tracker)
        {
            if (string.IsNullOrWhiteSpace(tracker))
            {
                return;
            }

            var trimmed = tracker.Trim();
            if (seen.Add(trimmed))
            {
                trackerUrls.Add(trimmed);
            }
        }

        /// <summary>
        /// Refuses to start a transfer which would fill the destination drive.
        /// Existing partial files count towards the download, so resuming a
        /// nearly complete torrent is still allowed on a full drive.
        /// </summary>
        private void EnsureSufficientFreeSpace(
            TorrentPreview preview,
            HashSet<string> selection,
            string savePath)
        {
            var requiredBytes = 0L;
            var selectedFiles = new List<TorrentPreviewFile>();
            foreach (var file in preview.Files)
            {
                if (selection.Contains(file.Path))
                {
                    selectedFiles.Add(file);
                    requiredBytes += Math.Max(0, file.Size);
                }
            }

            if (requiredBytes <= 0)
            {
                return;
            }

            var existingBytes = 0L;
            foreach (var file in selectedFiles)
            {
                try
                {
                    var relativePath = file.Path.Replace('/', Path.DirectorySeparatorChar);
                    var fileInfo = new FileInfo(Path.Combine(savePath, relativePath));
                    if (fileInfo.Exists)
                    {
                        existingBytes += Math.Min(fileInfo.Length, file.Size);
                    }
                }
                catch
                {
                    // A path which cannot be inspected simply does not count as
                    // already downloaded.
                }
            }

            string root;
            long availableBytes;
            try
            {
                root = Path.GetPathRoot(savePath);
                if (string.IsNullOrWhiteSpace(root))
                {
                    return;
                }

                var drive = new DriveInfo(root);
                if (!drive.IsReady)
                {
                    return;
                }

                availableBytes = drive.AvailableFreeSpace;
            }
            catch (Exception exception)
            {
                // A custom or network path may not expose free space. Do not
                // block the download just because the check was inconclusive.
                _logger.Warn(
                    "Downloads",
                    "The free space for '" + savePath + "' could not be checked.",
                    exception);
                return;
            }

            const long safetyMargin = 512L * 1024 * 1024;
            var remainingBytes = Math.Max(0, requiredBytes - existingBytes);
            if (remainingBytes + safetyMargin <= availableBytes)
            {
                return;
            }

            var message = "Not enough free space in '" + root + "'. This download needs about "
                + Formatters.Bytes(requiredBytes) + ", only "
                + Formatters.Bytes(availableBytes) + " is available"
                + (existingBytes > 0
                    ? " (about " + Formatters.Bytes(existingBytes) + " is already downloaded)"
                    : string.Empty)
                + ". Choose a folder on a drive with more free space.";
            _logger.Warn("Downloads", "Blocked '" + preview.Name + "': " + message);
            throw new TorrentException(message);
        }

        public async Task PauseAsync(TorrentDownload download)
        {
            if (download == null)
            {
                return;
            }

            // MonoTorrent only honours PauseAsync while the manager is in
            // Download or Hashing mode. A click which lands during the start
            // transition used to be a silent no-op, so the torrent kept
            // downloading. Wait for a pausable state instead and only report
            // success once the pause has actually taken effect.
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                var state = download.Manager.State;
                if (state == TorrentState.Paused
                    || state == TorrentState.HashingPaused
                    || state == TorrentState.Stopped)
                {
                    return;
                }

                if (state == TorrentState.Downloading
                    || state == TorrentState.Hashing
                    || state == TorrentState.FetchingHashes)
                {
                    await download.Manager.PauseAsync().ConfigureAwait(false);
                    await Task.Delay(150).ConfigureAwait(false);

                    state = download.Manager.State;
                    if (state == TorrentState.Paused
                        || state == TorrentState.HashingPaused
                        || state == TorrentState.Stopped)
                    {
                        _logger.Info("Downloads", "Paused '" + download.Name + "'.");
                        return;
                    }
                }

                await Task.Delay(250).ConfigureAwait(false);
            }

            throw new TorrentException(
                "The download is still starting. Try pausing it again in a moment.");
        }

        public async Task ResumeAsync(TorrentDownload download)
        {
            if (download == null)
            {
                return;
            }

            var state = download.Manager.State;
            if (state == TorrentState.Paused
                || state == TorrentState.HashingPaused
                || state == TorrentState.Stopped
                || state == TorrentState.Error)
            {
                await download.Manager.StartAsync().ConfigureAwait(false);
                // A parked download is handed to the engine now. Clear the flag
                // only after StartAsync succeeded, so a failed resume keeps
                // reporting the download as paused.
                download.ParkedPaused = false;
                _logger.Info("Downloads", "Resumed '" + download.Name + "'.");
            }
        }

        /// <summary>
        /// Removes the transfer from the engine and keeps any completed or
        /// partial files on disk. The UI asks before calling this.
        /// </summary>
        public async Task RemoveAsync(TorrentDownload download)
        {
            if (download == null)
            {
                return;
            }

            if (download.Manager.State != TorrentState.Stopped)
            {
                await download.Manager.StopAsync().ConfigureAwait(false);
            }

            var engine = EnsureEngine();
            // Remove only the transfer. Metadata and fast-resume entries stay in
            // the cache so re-adding the same magnet is instant and resumes the
            // existing files instead of starting from zero.
            await engine
                .RemoveAsync(download.Manager, RemoveMode.KeepAllData)
                .ConfigureAwait(false);
            _logger.Info("Downloads", "Removed '" + download.Name + "' from the engine.");
        }

        private ClientEngine EnsureEngine()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(BitTorrentDownloadService));
                }

                if (_engine != null)
                {
                    return _engine;
                }

                Directory.CreateDirectory(_cacheDirectory);
                var settings = new EngineSettingsBuilder
                {
                    CacheDirectory = _cacheDirectory,
                    // Keep DHT and incoming peers explicit so a future package
                    // default cannot silently turn the swarm off again.
                    DhtEndPoint = new IPEndPoint(IPAddress.Any, 0),
                    ListenEndPoints = new Dictionary<string, IPEndPoint>
                    {
                        { "ipv4", new IPEndPoint(IPAddress.Any, 0) },
                        { "ipv6", new IPEndPoint(IPAddress.IPv6Any, 0) }
                    },
                    // NAT-PMP/UPnP discovery has no router to talk to on many
                    // networks and can block engine startup for minutes. Skip it;
                    // outgoing tracker, DHT and peer connections still work.
                    AllowPortForwarding = false,
                    MaximumConnections = 300,
                    MaximumHalfOpenConnections = 32
                }.ToSettings();

                LoggerFactory.Register(new MonoTorrentLogSink(_logger));
                _engine = new ClientEngine(settings);
                _logger.Info(
                    "Downloads",
                    "BitTorrent engine started with cache '" + _cacheDirectory
                    + "' (300 connections, 32 half-open, DHT and incoming peers enabled, port mapping off).");
                return _engine;
            }
        }

        public void Dispose()
        {
            ClientEngine engine;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                engine = _engine;
                _engine = null;
            }

            if (engine == null)
            {
                return;
            }

            try
            {
                engine.StopAllAsync(TimeSpan.FromSeconds(2)).Wait(TimeSpan.FromSeconds(3));
            }
            catch (Exception exception)
            {
                _logger.Warn("Downloads", "The BitTorrent engine was slow to stop.", exception);
            }

            try
            {
                engine.Dispose();
            }
            catch (Exception exception)
            {
                _logger.Warn("Downloads", "The BitTorrent engine could not be disposed.", exception);
            }
        }
    }
}
