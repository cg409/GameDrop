using System;
using System.Collections.Generic;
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
    public sealed class DownloadEntryEventArgs : EventArgs
    {
        public DownloadEntryEventArgs(DownloadEntryViewModel entry)
        {
            Entry = entry;
        }

        public DownloadEntryViewModel Entry { get; private set; }
    }

    /// <summary>
    /// The single transfer queue for the whole app. Owns the polling timer,
    /// persistence of the queue and every pause/resume/remove operation.
    /// </summary>
    public sealed class DownloadsViewModel : ObservableObject
    {
        private readonly BitTorrentDownloadService _downloadService;
        private readonly DirectDownloadService _directService;
        private readonly NotificationService _notifications;
        private readonly UserPreferencesService _preferences;
        private readonly DownloadSessionStore _sessionStore;
        private readonly IDialogService _dialogs;
        private readonly IAppLogger _logger;
        private readonly Func<DateTimeOffset> _clock;
        private readonly SpeedBaselineStore _speedBaseline;
        private const double SpeedBaselineSampleSeconds = 4d;
        private DateTimeOffset _lastBaselineSampleUtc;
        private readonly DispatcherTimer _timer;
        private readonly SemaphoreSlim _scheduleGate = new SemaphoreSlim(1, 1);
        private readonly HashSet<DownloadEntryViewModel> _removingEntries =
            new HashSet<DownloadEntryViewModel>();
        private readonly CancellationTokenSource _restoreCancellation =
            new CancellationTokenSource();
        private string _summary = "Nothing downloading";
        private string _footerNote;
        private DateTime _lastTransferSnapshotUtc = DateTime.MinValue;
        private bool _restoreStarted;
        private bool _shutdown;
        private bool _sessionLoaded;
        private bool _hadSavedRecords;
        private bool _userRemovedAll;

        public DownloadsViewModel(
            BitTorrentDownloadService downloadService,
            NotificationService notifications,
            UserPreferencesService preferences,
            DownloadSessionStore sessionStore,
            IDialogService dialogs,
            IAppLogger logger,
            DirectDownloadService directDownloadService = null,
            Func<DateTimeOffset> clock = null,
            SpeedBaselineStore speedBaseline = null)
        {
            _downloadService = downloadService ?? throw new ArgumentNullException(nameof(downloadService));
            _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
            _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
            _sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
            _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
            _logger = logger ?? NullAppLogger.Instance;
            _directService = directDownloadService;
            _clock = clock ?? (() => DateTimeOffset.Now);
            _speedBaseline = speedBaseline ?? new SpeedBaselineStore(null, _logger);

            Entries = new ObservableCollection<DownloadEntryViewModel>();
            ToggleEntryCommand = new AsyncRelayCommand(
                parameter => ToggleEntryAsync(parameter as DownloadEntryViewModel),
                parameter => CanToggle(parameter as DownloadEntryViewModel),
                exception => ReportOperationError("pause or resume that download", exception));
            DismissEntryCommand = new AsyncRelayCommand(
                parameter => DismissEntryAsync(parameter as DownloadEntryViewModel),
                parameter => parameter is DownloadEntryViewModel,
                exception => ReportOperationError("remove that download", exception));
            OpenEntryCommand = new RelayCommand(OpenEntry);
            RefreshFooterNote();
            _preferences.PreferencesChanged += (sender, args) =>
            {
                RefreshFooterNote();
                RequestScheduleEnforcement();
            };

            _timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(700)
            };
            _timer.Tick += (sender, args) =>
            {
                Refresh();
                RequestScheduleEnforcement();
            };
        }

        public ObservableCollection<DownloadEntryViewModel> Entries { get; private set; }

        public bool HasEntries
        {
            get { return Entries.Count > 0; }
        }

        public bool IsEmpty
        {
            get { return Entries.Count == 0; }
        }

        public string Summary
        {
            get { return _summary; }
            private set { SetProperty(ref _summary, value); }
        }

        public string FooterNote
        {
            get { return _footerNote; }
            private set { SetProperty(ref _footerNote, value); }
        }

        public AsyncRelayCommand ToggleEntryCommand { get; private set; }
        public AsyncRelayCommand DismissEntryCommand { get; private set; }
        public RelayCommand OpenEntryCommand { get; private set; }

        public event EventHandler<DownloadEntryEventArgs> EntryActivated;
        public event EventHandler<DownloadEntryEventArgs> DownloadCompleted;
        public event EventHandler Updated;

        public Task OnActivatedAsync()
        {
            Refresh();
            RefreshFooterNote();
            return Task.CompletedTask;
        }

        public DownloadEntryViewModel Track(IQueueDownload download, InstallOptions installOptions = null)
        {
            if (download == null)
            {
                throw new ArgumentNullException(nameof(download));
            }

            var entry = new DownloadEntryViewModel(download, installOptions);
            Entries.Add(entry);
            entry.Refresh();

            if (!DownloadSchedule.IsAllowed(_preferences, _clock()))
            {
                entry.MarkScheduled(DownloadSchedule.DescribeWaiting(_preferences));
                if (entry.UnderlyingState == TorrentTransferState.Starting
                    || entry.UnderlyingState == TorrentTransferState.Downloading
                    || entry.UnderlyingState == TorrentTransferState.Verifying)
                {
                    // A torrent starts inside the engine immediately, so pause
                    // it in the background. A direct download added while
                    // blocked is parked paused before it ever touches the
                    // network.
                    PauseEntryForSchedule(entry);
                }
            }

            _timer.Start();
            OnPropertyChanged("HasEntries");
            OnPropertyChanged("IsEmpty");
            RefreshSummary();
            RaiseUpdated();
            SaveSession();
            return entry;
        }

        public async Task<bool> ToggleAsync(DownloadEntryViewModel entry)
        {
            if (entry == null)
            {
                return false;
            }

            var wasPaused = entry.State == TorrentTransferState.Paused
                || entry.State == TorrentTransferState.Stopped;
            try
            {
                if (entry.State == TorrentTransferState.Scheduled)
                {
                    // Pausing a scheduled transfer turns it into a plain
                    // manual pause: it drops out of the schedule and stays
                    // paused until the user resumes it, even when the
                    // allowed window opens.
                    entry.ClearScheduled();
                    entry.SetUserPaused(true);
                    await PauseEngineAsync(entry).ConfigureAwait(true);
                }
                else if (wasPaused)
                {
                    if (!DownloadSchedule.IsAllowed(_preferences, _clock()))
                    {
                        // Resume requested outside the allowed window: hold
                        // it as scheduled without starting the engine.
                        entry.SetUserPaused(false);
                        entry.MarkScheduled(DownloadSchedule.DescribeWaiting(_preferences));
                        entry.Refresh();
                        RefreshSummary();
                        RaiseUpdated();
                        SaveSession();
                        _notifications.Show(
                            "Download scheduled: " + entry.Title,
                            NotificationKind.Information);
                        return true;
                    }

                    entry.ClearScheduled();
                    await ResumeEngineAsync(entry).ConfigureAwait(true);
                    entry.SetUserPaused(false);
                }
                else if (entry.State == TorrentTransferState.Starting
                    || entry.State == TorrentTransferState.Downloading
                    || entry.State == TorrentTransferState.Verifying)
                {
                    await PauseEngineAsync(entry).ConfigureAwait(true);
                    entry.SetUserPaused(true);
                    entry.ClearScheduled();
                }
                else
                {
                    return false;
                }

                entry.Refresh();
                RefreshSummary();
                RaiseUpdated();
                SaveSession();
                return true;
            }
            catch (Exception exception)
            {
                ReportOperationError(
                    wasPaused ? "resume that download" : "pause that download",
                    exception);
                return false;
            }
        }

        public async Task<bool> RemoveAsync(DownloadEntryViewModel entry)
        {
            if (entry == null || _removingEntries.Contains(entry))
            {
                return false;
            }

            var index = Entries.IndexOf(entry);
            if (index < 0)
            {
                return false;
            }

            // Remove the row right away so the list and the detail pane never
            // hold a row that is about to disappear. The engine detach happens
            // underneath; if it fails the row is put back exactly where it was.
            var previousUserRemovedAll = _userRemovedAll;
            _removingEntries.Add(entry);
            Entries.RemoveAt(index);
            if (Entries.Count == 0)
            {
                // Only an explicit user removal may persist an empty queue.
                // This keeps an unexpected empty list from deleting history.
                _userRemovedAll = true;
                _timer.Stop();
                Summary = "Nothing downloading";
            }
            else
            {
                RefreshSummary();
            }

            OnPropertyChanged("HasEntries");
            OnPropertyChanged("IsEmpty");
            RaiseUpdated();
            SaveSession();

            try
            {
                if (entry.Download != null)
                {
                    await RemoveEngineAsync(entry).ConfigureAwait(true);
                }
                else
                {
                    _logger.Info(
                        "Downloads",
                        "Removed the saved download '" + entry.Title + "' before it was restored.");
                }

                _removingEntries.Remove(entry);
                return true;
            }
            catch (Exception exception)
            {
                var reinsertAt = Math.Max(0, Math.Min(index, Entries.Count));
                Entries.Insert(reinsertAt, entry);
                _userRemovedAll = previousUserRemovedAll;
                if (!_shutdown && Entries.Count > 0)
                {
                    _timer.Start();
                }

                RefreshSummary();
                OnPropertyChanged("HasEntries");
                OnPropertyChanged("IsEmpty");
                RaiseUpdated();
                SaveSession();
                _removingEntries.Remove(entry);
                ReportOperationError("remove that download", exception);
                return false;
            }
        }

        /// <summary>
        /// Re-adds every saved transfer after a restart. The files and the
        /// fast-resume data stay on disk, so MonoTorrent verifies what is
        /// already there and continues from that point. Nothing is deleted.
        /// </summary>
        public async Task RestoreAsync()
        {
            if (_restoreStarted)
            {
                return;
            }

            _restoreStarted = true;

            IReadOnlyList<PersistedDownload> saved;
            try
            {
                saved = _sessionStore.Load();
            }
            catch (Exception exception)
            {
                _logger.Error("Downloads", "The saved download queue could not be loaded.", exception);
                return;
            }

            // From this point on the in-memory queue reflects the saved file.
            // Before it, SaveSession must never touch the file, otherwise a
            // quick exit (or a forwarded second instance) would erase it.
            _sessionLoaded = true;
            _hadSavedRecords = saved.Count > 0;
            _userRemovedAll = false;

            var pending = new List<DownloadEntryViewModel>();
            foreach (var record in saved)
            {
                try
                {
                    var entry = new DownloadEntryViewModel(record);
                    Entries.Add(entry);
                    pending.Add(entry);
                }
                catch (Exception exception)
                {
                    _logger.Warn(
                        "Downloads",
                        "A saved download row could not be created.",
                        exception);
                }
            }

            if (pending.Count == 0)
            {
                return;
            }

            _timer.Start();
            OnPropertyChanged("HasEntries");
            OnPropertyChanged("IsEmpty");
            RefreshSummary();
            RaiseUpdated();
            _logger.Info(
                "Downloads",
                "Restoring " + pending.Count + " saved download(s).");

            var cancellationToken = _restoreCancellation.Token;
            foreach (var entry in pending)
            {
                if (_shutdown || cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                // Let the queue paint before metadata lookup, disk checks and
                // hash verification start.
                await Task.Yield();
                try
                {
                    await RestoreEntryAsync(entry, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    if (_shutdown || !Entries.Contains(entry))
                    {
                        break;
                    }

                    _logger.Error(
                        "Downloads",
                        "The saved download '" + entry.Title + "' could not be resumed.",
                        exception);
                    entry.MarkRestoreFailed(DescribeRestoreError(exception));
                    _notifications.Show(
                        "Could not resume " + entry.Title + ". It will be retried next time GameDrop starts.",
                        NotificationKind.Warning);
                }

                RefreshSummary();
                RaiseUpdated();
                SaveSession();
            }

            if (!_shutdown)
            {
                _logger.Info("Downloads", "Saved download queue restored.");
            }
        }

        private async Task RestoreEntryAsync(
            DownloadEntryViewModel entry,
            CancellationToken cancellationToken)
        {
            var allowed = DownloadSchedule.IsAllowed(_preferences, _clock());
            // A manual pause always wins. Otherwise a restore outside the
            // allowed window waits for the schedule instead of starting.
            var startPaused = entry.ResumePaused || !allowed;
            var waitForSchedule = !entry.ResumePaused && !allowed;
            var scheduledReason = DownloadSchedule.DescribeWaiting(_preferences);

            if (entry.IsDirect)
            {
                if (_directService == null)
                {
                    throw new InvalidOperationException(
                        "The direct download service is unavailable.");
                }

                _logger.Info(
                    "Downloads",
                    "Restoring '" + entry.Title + "' from '" + entry.SavePath + "'.");
                var localPreview = DirectDownloadService.BuildLocalPreview(
                    entry.MagnetUri,
                    entry.Title);
                var direct = await _directService.StartAsync(
                    localPreview,
                    entry.SavePath,
                    entry.Title,
                    startPaused,
                    resumeExisting: true).ConfigureAwait(true);

                // The user may have removed this row while it was being restored.
                if (_shutdown || cancellationToken.IsCancellationRequested || !Entries.Contains(entry))
                {
                    await _directService.RemoveAsync(direct).ConfigureAwait(true);
                    return;
                }

                if (waitForSchedule)
                {
                    entry.MarkScheduled(scheduledReason);
                }

                entry.Attach(direct);
                _logger.Info(
                    "Downloads",
                    "Restored direct download '" + entry.Title + "'"
                    + (entry.IsScheduled ? ", scheduled." : (entry.UserPaused ? ", paused." : ".")));
                return;
            }

            var magnet = entry.MagnetUri;
            if (string.IsNullOrWhiteSpace(magnet))
            {
                if (string.IsNullOrWhiteSpace(entry.InfoHash))
                {
                    throw new InvalidOperationException(
                        "The saved magnet link and info hash are both missing.");
                }

                magnet = "magnet:?xt=urn:btih:" + entry.InfoHash.Trim()
                    + "&dn=" + Uri.EscapeDataString(entry.Title ?? "Torrent download");
            }
            else
            {
                magnet = magnet.Trim();
            }

            _logger.Info(
                "Downloads",
                "Restoring '" + entry.Title + "' from '" + entry.SavePath + "'.");
            var preview = await _downloadService.LoadPreviewAsync(magnet, cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            if (_shutdown || !Entries.Contains(entry))
            {
                return;
            }

            var selected = entry.SelectedPaths
                .Where(savedPath => preview.Files.Any(
                    file => string.Equals(file.Path, savedPath, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (selected.Count == 0)
            {
                selected = preview.Files.Select(file => file.Path).ToList();
                _logger.Warn(
                    "Downloads",
                    "The saved file selection for '" + entry.Title
                    + "' no longer matches the torrent; restoring all files.");
            }

            var download = await _downloadService.StartAsync(
                preview,
                entry.SavePath,
                selected,
                startPaused).ConfigureAwait(true);

            // The user may have removed this row while it was being restored.
            // Do not leave an invisible transfer running in the engine.
            if (_shutdown || cancellationToken.IsCancellationRequested || !Entries.Contains(entry))
            {
                await _downloadService.RemoveAsync(download).ConfigureAwait(true);
                return;
            }

            if (waitForSchedule)
            {
                entry.MarkScheduled(scheduledReason);
            }

            entry.Attach(download);

            _logger.Info(
                "Downloads",
                "Restored '" + entry.Title + "' with " + selected.Count
                + " selected file(s)"
                + (entry.IsScheduled ? ", scheduled." : (entry.UserPaused ? ", paused." : ".")));
        }

        /// <summary>
        /// Stops the restore loop before the engine is disposed. The queue file
        /// itself is saved separately by the app.
        /// </summary>
        public void Shutdown()
        {
            _shutdown = true;
            try
            {
                _timer.Stop();
            }
            catch
            {
                // Shutdown must not throw.
            }

            try
            {
                _restoreCancellation.Cancel();
            }
            catch
            {
                // Shutdown must not throw.
            }
        }

        /// <summary>
        /// Writes the current queue. Called after every add, pause, resume and
        /// removal, and once more on exit. Progress itself lives in the torrent
        /// fast-resume cache, not in this file.
        /// </summary>
        public void SaveSession()
        {
            if (!_sessionLoaded)
            {
                // The saved queue has not been read yet. Writing now would
                // replace it with an empty list when the app closes early.
                return;
            }

            var records = new List<PersistedDownload>();
            foreach (var entry in Entries)
            {
                var record = CreateSavedDownload(entry);
                if (record != null)
                {
                    records.Add(record);
                }
            }

            if (records.Count == 0 && !_userRemovedAll)
            {
                // Nothing was loaded or the list changed unexpectedly. Keep
                // the on-disk queue rather than silently deleting downloads.
                if (_hadSavedRecords)
                {
                    _logger.Warn(
                        "Downloads",
                        "Skipped saving an empty download queue because no download was removed by the user.");
                }

                return;
            }

            _sessionStore.Save(records);
        }

        private static PersistedDownload CreateSavedDownload(DownloadEntryViewModel entry)
        {
            if (entry == null
                || string.IsNullOrWhiteSpace(entry.SavePath)
                || (string.IsNullOrWhiteSpace(entry.MagnetUri)
                    && string.IsNullOrWhiteSpace(entry.InfoHash)))
            {
                return null;
            }

            var options = entry.InstallOptions;
            var isPending = entry.IsPendingRestore;
            return new PersistedDownload
            {
                MagnetUri = entry.MagnetUri,
                Name = entry.Title,
                InfoHash = entry.InfoHash,
                SavePath = entry.SavePath,
                SelectedPaths = entry.SelectedPaths.ToList(),
                AddedAt = entry.AddedAt,
                Paused = isPending ? entry.ResumePaused : entry.UserPaused,
                Scheduled = isPending
                    ? entry.ResumeScheduled && !entry.ResumePaused
                    : (entry.IsScheduled && !entry.UserPaused),
                IsDirect = entry.IsDirect,
                AutoInstall = entry.AutoInstall,
                InstallPath = options.InstallPath,
                AllowVisualCpp = options.AllowVisualCpp,
                AllowDirectX = options.AllowDirectX,
                UacAcknowledged = options.UacAcknowledged,
                LimitMemoryTo2Gb = options.LimitMemoryTo2Gb
            };
        }

        private static string DescribeRestoreError(Exception exception)
        {
            var torrentException = exception as TorrentException;
            if (torrentException != null)
            {
                return torrentException.Message;
            }

            return "The download could not be restored: " + exception.Message;
        }

        /// <summary>
        /// Checks the schedule off the current call stack. Called from the
        /// polling timer and from the preferences change event; both run on the
        /// UI thread and <see cref="EnforceScheduleAsync"/> is serialized.
        /// </summary>
        private void RequestScheduleEnforcement()
        {
            if (_shutdown)
            {
                return;
            }

            var task = EnforceScheduleSafeAsync();
        }

        private async Task EnforceScheduleSafeAsync()
        {
            try
            {
                await EnforceScheduleAsync().ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                if (!_shutdown)
                {
                    _logger.Warn("Downloads", "The download schedule could not be applied.", exception);
                }
            }
        }

        /// <summary>
        /// Applies the current download schedule to the queue: resumes waiting
        /// transfers once the window is open, and pauses running transfers
        /// when a stop time closed the window. A start-only rule never pauses
        /// already running transfers; the start time only gates new, resumed
        /// and restored transfers.
        /// </summary>
        public async Task EnforceScheduleAsync()
        {
            if (_shutdown)
            {
                return;
            }

            await _scheduleGate.WaitAsync().ConfigureAwait(true);
            try
            {
                if (_shutdown || Entries.Count == 0)
                {
                    return;
                }

                var now = _clock();
                if (DownloadSchedule.IsAllowed(_preferences, now))
                {
                    await ResumeScheduledEntriesAsync().ConfigureAwait(true);
                    return;
                }

                if (DownloadSchedule.ShouldPauseRunning(_preferences, now))
                {
                    await PauseForClosedWindowAsync().ConfigureAwait(true);
                }
            }
            finally
            {
                _scheduleGate.Release();
            }
        }

        private async Task ResumeScheduledEntriesAsync()
        {
            var resumed = new List<string>();
            var changed = false;
            foreach (var entry in Entries.ToList())
            {
                if (_shutdown)
                {
                    break;
                }

                if (!entry.IsScheduled
                    || entry.UserPaused
                    || entry.IsPendingRestore
                    || entry.Download == null)
                {
                    continue;
                }

                if (entry.UnderlyingState == TorrentTransferState.Completed
                    || entry.UnderlyingState == TorrentTransferState.Failed)
                {
                    continue;
                }

                entry.ClearScheduled();
                try
                {
                    await ResumeEngineAsync(entry).ConfigureAwait(true);
                    entry.SetUserPaused(false);
                    resumed.Add(entry.Title);
                    changed = true;
                }
                catch (Exception exception)
                {
                    entry.MarkScheduled(DownloadSchedule.DescribeWaiting(_preferences));
                    _logger.Warn(
                        "Downloads",
                        "The scheduled download '" + entry.Title + "' could not be resumed.",
                        exception);
                }

                entry.Refresh();
            }

            if (!changed)
            {
                return;
            }

            RefreshSummary();
            RaiseUpdated();
            SaveSession();

            if (resumed.Count == 1)
            {
                _notifications.Show(
                    "Download resumed: " + resumed[0],
                    NotificationKind.Success);
            }
            else if (resumed.Count > 1)
            {
                _notifications.Show(
                    "Downloads resumed: " + string.Join(", ", resumed),
                    NotificationKind.Success);
            }
        }

        private async Task PauseForClosedWindowAsync()
        {
            var reason = DownloadSchedule.DescribeWaiting(_preferences);
            var pausedTitles = new List<string>();
            var changed = false;
            foreach (var entry in Entries.ToList())
            {
                if (_shutdown)
                {
                    break;
                }

                if (entry.IsPendingRestore
                    || entry.Download == null
                    || entry.UserPaused)
                {
                    continue;
                }

                var underlying = entry.UnderlyingState;
                if (underlying != TorrentTransferState.Starting
                    && underlying != TorrentTransferState.Downloading
                    && underlying != TorrentTransferState.Verifying)
                {
                    continue;
                }

                var wasScheduled = entry.IsScheduled;
                try
                {
                    await PauseEngineAsync(entry).ConfigureAwait(true);
                }
                catch (Exception exception)
                {
                    _logger.Warn(
                        "Downloads",
                        "The download '" + entry.Title + "' could not be paused for the download schedule.",
                        exception);
                    continue;
                }

                if (_shutdown)
                {
                    break;
                }

                entry.MarkScheduled(reason);
                entry.Refresh();
                changed = true;
                if (!wasScheduled)
                {
                    pausedTitles.Add(entry.Title);
                }
            }

            if (!changed)
            {
                return;
            }

            RefreshSummary();
            RaiseUpdated();
            SaveSession();

            if (pausedTitles.Count == 1)
            {
                _notifications.Show(
                    "Download paused for the schedule: " + pausedTitles[0],
                    NotificationKind.Information);
            }
            else if (pausedTitles.Count > 1)
            {
                _notifications.Show(
                    "Downloads paused for the schedule: " + string.Join(", ", pausedTitles),
                    NotificationKind.Information);
            }
        }

        /// <summary>
        /// Parks a transfer that became active while the schedule was closed.
        /// Used by <see cref="Track"/> for torrents, which start inside the
        /// engine before the queue row exists. Fire-and-forget: the row is
        /// already marked scheduled, and the underlying pause settles within a
        /// moment.
        /// </summary>
        private void PauseEntryForSchedule(DownloadEntryViewModel entry)
        {
            if (entry == null || entry.Download == null)
            {
                return;
            }

            var task = PauseEntryForScheduleAsync(entry);
        }

        private async Task PauseEntryForScheduleAsync(DownloadEntryViewModel entry)
        {
            try
            {
                await PauseEngineAsync(entry).ConfigureAwait(true);
                if (_shutdown || !Entries.Contains(entry))
                {
                    return;
                }

                entry.Refresh();
                RefreshSummary();
                RaiseUpdated();
                SaveSession();
            }
            catch (Exception exception)
            {
                if (!_shutdown)
                {
                    _logger.Warn(
                        "Downloads",
                        "The download '" + entry.Title + "' could not be paused for the schedule.",
                        exception);
                }
            }
        }

        private Task PauseEngineAsync(DownloadEntryViewModel entry)
        {
            var download = entry == null ? null : entry.Download;
            if (download == null)
            {
                return Task.CompletedTask;
            }

            if (download.IsDirect)
            {
                var direct = download as DirectDownload;
                if (direct == null)
                {
                    return Task.CompletedTask;
                }

                return _directService != null
                    ? _directService.PauseAsync(direct)
                    : direct.PauseAsync();
            }

            var torrent = download as TorrentDownload;
            return torrent == null
                ? Task.CompletedTask
                : _downloadService.PauseAsync(torrent);
        }

        private Task ResumeEngineAsync(DownloadEntryViewModel entry)
        {
            var download = entry == null ? null : entry.Download;
            if (download == null)
            {
                return Task.CompletedTask;
            }

            if (download.IsDirect)
            {
                var direct = download as DirectDownload;
                if (direct == null)
                {
                    return Task.CompletedTask;
                }

                if (_directService != null)
                {
                    return _directService.ResumeAsync(direct);
                }

                direct.Resume();
                return Task.CompletedTask;
            }

            var torrent = download as TorrentDownload;
            return torrent == null
                ? Task.CompletedTask
                : _downloadService.ResumeAsync(torrent);
        }

        private Task RemoveEngineAsync(DownloadEntryViewModel entry)
        {
            var download = entry == null ? null : entry.Download;
            if (download == null)
            {
                return Task.CompletedTask;
            }

            if (download.IsDirect)
            {
                var direct = download as DirectDownload;
                if (direct == null)
                {
                    return Task.CompletedTask;
                }

                return _directService != null
                    ? _directService.RemoveAsync(direct)
                    : direct.StopAsync();
            }

            var torrent = download as TorrentDownload;
            return torrent == null
                ? Task.CompletedTask
                : _downloadService.RemoveAsync(torrent);
        }

        public void Refresh()
        {
            if (Entries.Count == 0)
            {
                _timer.Stop();
                return;
            }

            foreach (var entry in Entries)
            {
                entry.Refresh();
                if (entry.State == TorrentTransferState.Completed && !entry.CompletionNotified)
                {
                    entry.CompletionNotified = true;
                    _notifications.Show(
                        "Download complete: " + entry.Title,
                        NotificationKind.Success);
                    var completed = DownloadCompleted;
                    if (completed != null)
                    {
                        completed(this, new DownloadEntryEventArgs(entry));
                    }
                }
            }

            UpdateSpeedBaselineAndDiagnosis();
            LogTransferSnapshot();
            RefreshSummary();
            RaiseUpdated();
        }

        /// <summary>
        /// Samples the combined download rate into the user's persisted speed
        /// baseline, then asks every row to explain a slow transfer relative
        /// to that baseline rather than a fixed threshold.
        /// </summary>
        private void UpdateSpeedBaselineAndDiagnosis()
        {
            var now = _clock();
            var aggregateRate = 0L;
            foreach (var entry in Entries)
            {
                if (entry.State == TorrentTransferState.Downloading && entry.DownloadRate > 0)
                {
                    aggregateRate += entry.DownloadRate;
                }
            }

            if (aggregateRate > 0)
            {
                var firstSample = _lastBaselineSampleUtc == default(DateTimeOffset);
                var elapsed = firstSample
                    ? double.MaxValue
                    : (now - _lastBaselineSampleUtc).TotalSeconds;
                if (firstSample || elapsed >= SpeedBaselineSampleSeconds || elapsed < 0d)
                {
                    _speedBaseline.Record(aggregateRate, now);
                    _lastBaselineSampleUtc = now;
                }
            }

            double? baseline = _speedBaseline.HasBaseline
                ? _speedBaseline.AverageBytesPerSecond
                : (double?)null;
            foreach (var entry in Entries)
            {
                entry.ApplySpeedBaseline(baseline, aggregateRate, now);
            }
        }

        /// <summary>
        /// Writes a low-frequency peer/speed snapshot so a slow swarm can be
        /// diagnosed from the log without attaching a debugger.
        /// </summary>
        private void LogTransferSnapshot()
        {
            var now = DateTime.UtcNow;
            if (now - _lastTransferSnapshotUtc < TimeSpan.FromSeconds(30))
            {
                return;
            }

            var active = Entries
                .Where(entry => entry.State == TorrentTransferState.Downloading)
                .ToList();
            if (active.Count == 0)
            {
                return;
            }

            _lastTransferSnapshotUtc = now;
            foreach (var entry in active)
            {
                _logger.Info(
                    "Downloads",
                    "Transfer snapshot: '" + entry.Title + "' "
                    + entry.ProgressText + ", " + entry.DownloadRateText
                    + ", " + entry.Connections + " connected / "
                    + entry.Peers + " known peers, " + entry.Seeds
                    + " seeds, " + entry.Leeches + " leechers, ETA "
                    + entry.EtaText + ".");
            }
        }

        public void RefreshSummary()
        {
            var downloading = 0;
            var scheduled = 0;
            var paused = 0;
            var ready = 0;
            var failed = 0;
            var downloadRate = 0L;
            foreach (var entry in Entries)
            {
                switch (entry.State)
                {
                    case TorrentTransferState.Starting:
                    case TorrentTransferState.Downloading:
                    case TorrentTransferState.Verifying:
                        downloading++;
                        downloadRate += entry.DownloadRate;
                        break;
                    case TorrentTransferState.Scheduled:
                        scheduled++;
                        break;
                    case TorrentTransferState.Paused:
                        paused++;
                        break;
                    case TorrentTransferState.Completed:
                        ready++;
                        break;
                    case TorrentTransferState.Failed:
                        failed++;
                        break;
                }
            }

            if (Entries.Count == 0)
            {
                Summary = "Nothing downloading";
                return;
            }

            var parts = new List<string>(6);
            if (downloading > 0)
            {
                var text = downloading + " downloading";
                if (downloadRate > 0)
                {
                    text += "  ·  " + TorrentFormatting.Rate(downloadRate);
                }

                parts.Add(text);
            }

            if (scheduled > 0)
            {
                parts.Add(scheduled + " scheduled");
            }

            if (paused > 0)
            {
                parts.Add(paused + " paused");
            }

            if (ready > 0)
            {
                parts.Add(ready + " ready");
            }

            if (failed > 0)
            {
                parts.Add(failed + " failed");
            }

            Summary = string.Join("  ·  ", parts);
        }

        private bool CanToggle(DownloadEntryViewModel entry)
        {
            return entry != null
                && (entry.State == TorrentTransferState.Starting
                    || entry.State == TorrentTransferState.Downloading
                    || entry.State == TorrentTransferState.Paused
                    || entry.State == TorrentTransferState.Verifying
                    || entry.State == TorrentTransferState.Stopped
                    || entry.State == TorrentTransferState.Scheduled);
        }

        private async Task ToggleEntryAsync(DownloadEntryViewModel entry)
        {
            await ToggleAsync(entry);
        }

        private async Task DismissEntryAsync(DownloadEntryViewModel entry)
        {
            if (entry == null)
            {
                return;
            }

            // Completed and failed rows can be cleared directly. A download
            // which is still running or paused detaches from the engine on
            // removal, so confirm it first. Its files always stay on disk.
            if (entry.State != TorrentTransferState.Completed
                && entry.State != TorrentTransferState.Failed)
            {
                var confirmed = await _dialogs.ConfirmAsync(
                    "Remove download",
                    "Remove \"" + entry.Title + "\" from GameDrop?\n\n"
                    + "Files that have already been downloaded will stay in:\n"
                    + entry.SavePath,
                    "Remove",
                    "Keep");
                if (!confirmed)
                {
                    return;
                }
            }

            await RemoveAsync(entry);
        }

        private void OpenEntry(object parameter)
        {
            var entry = parameter as DownloadEntryViewModel;
            if (entry == null)
            {
                return;
            }

            var handler = EntryActivated;
            if (handler != null)
            {
                handler(this, new DownloadEntryEventArgs(entry));
            }
        }

        private void RefreshFooterNote()
        {
            if (!_preferences.MagnetHandlerEnabled)
            {
                FooterNote = "Magnet handling is off. Turn it on in Settings › Magnet links to open magnet links in GameDrop.";
                return;
            }

            if (MagnetProtocolRegistrar.IsDefaultHandler())
            {
                FooterNote = "Magnet links open GameDrop. Active transfers run inside GameDrop.";
                return;
            }

            var current = MagnetProtocolRegistrar.GetCurrentHandlerName() ?? "Another app";
            FooterNote = current + " currently owns magnet links. Choose Use GameDrop in Settings › Magnet links to switch.";
        }

        private void RaiseUpdated()
        {
            var handler = Updated;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
        }

        private void ReportOperationError(string action, Exception exception)
        {
            _logger.Error("Downloads", "Could not " + action + ".", exception);
            _notifications.Show(
                "GameDrop could not " + action + ". " + exception.Message,
                NotificationKind.Error);
        }
    }
}
