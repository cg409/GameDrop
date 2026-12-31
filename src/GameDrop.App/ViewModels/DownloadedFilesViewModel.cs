using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using System.Globalization;
using GameDrop.App.Infrastructure;
using GameDrop.App.Services;

namespace GameDrop.App.ViewModels
{
    /// <summary>
    /// The "Downloaded files" library. It keeps completed downloads even after
    /// their transfer row is removed, accepts repack folders the user adds by
    /// hand, detects whether a silent installer can be used, and drives the
    /// elevated install helper while reporting live progress. Removing an item
    /// here never deletes files from disk.
    /// </summary>
    public sealed class DownloadedFilesViewModel : ObservableObject
    {
        private readonly DownloadedLibraryStore _store;
        private readonly AutoInstallService _autoInstall;
        private readonly UserPreferencesService _preferences;
        private readonly IDialogService _dialogs;
        private readonly NotificationService _notifications;
        private readonly IAppLogger _logger;
        private readonly Dispatcher _dispatcher;
        private readonly Dictionary<string, DownloadedItemViewModel> _itemsById =
            new Dictionary<string, DownloadedItemViewModel>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DownloadedItemViewModel> _jobToItem =
            new Dictionary<string, DownloadedItemViewModel>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _itemToJob =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<DownloadEntryViewModel, PendingAutoInstall> _pendingAutoInstalls =
            new Dictionary<DownloadEntryViewModel, PendingAutoInstall>();
        // Transfers for which a waiting helper was already attempted (whether
        // the user accepted, cancelled the UAC prompt, or the launch failed).
        // Prevents re-prompting on every transfer refresh while the download
        // is still running; the normal completion flow still asks again.
        private readonly HashSet<DownloadEntryViewModel> _preauthAttempted =
            new HashSet<DownloadEntryViewModel>();
        private readonly object _pendingGate = new object();
        private bool _loaded;
        private bool _shutdown;
        private DispatcherTimer _progressTimer;

        public DownloadedFilesViewModel(
            DownloadedLibraryStore store,
            AutoInstallService autoInstall,
            UserPreferencesService preferences,
            IDialogService dialogs,
            NotificationService notifications,
            IAppLogger logger)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _autoInstall = autoInstall ?? throw new ArgumentNullException(nameof(autoInstall));
            _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
            _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
            _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
            _logger = logger ?? NullAppLogger.Instance;
            _dispatcher = Application.Current != null
                ? Application.Current.Dispatcher
                : Dispatcher.CurrentDispatcher;

            Items = new ObservableCollection<DownloadedItemViewModel>();
            OpenFolderCommand = new RelayCommand(
                parameter => OpenFolder(parameter as DownloadedItemViewModel),
                parameter => parameter is DownloadedItemViewModel);
            InstallCommand = new AsyncRelayCommand(
                InstallAsync,
                parameter =>
                {
                    var item = parameter as DownloadedItemViewModel;
                    return item != null && item.CanInstall;
                },
                exception => ReportError("open the install setup", exception));
            PlayCommand = new RelayCommand(
                parameter => Play(parameter as DownloadedItemViewModel),
                parameter =>
                {
                    var item = parameter as DownloadedItemViewModel;
                    return item != null && item.CanPlay;
                });
            RunInstallerCommand = new RelayCommand(
                parameter => RunInstaller(parameter as DownloadedItemViewModel),
                parameter =>
                {
                    var item = parameter as DownloadedItemViewModel;
                    return item != null && item.CanRunInstaller;
                });
            CancelInstallCommand = new RelayCommand(
                parameter => CancelInstall(parameter as DownloadedItemViewModel),
                parameter =>
                {
                    var item = parameter as DownloadedItemViewModel;
                    return item != null && item.CanCancel;
                });
            OpenLogCommand = new RelayCommand(
                parameter => OpenLog(parameter as DownloadedItemViewModel),
                parameter =>
                {
                    var item = parameter as DownloadedItemViewModel;
                    return item != null && item.HasLog;
                });
            AddFolderCommand = new AsyncRelayCommand(
                AddFolderAsync,
                _ => !_shutdown,
                exception => ReportError("add a folder", exception));
            RemoveCommand = new AsyncRelayCommand(
                RemoveAsync,
                parameter =>
                {
                    var item = parameter as DownloadedItemViewModel;
                    return item != null && item.CanRemove;
                },
                exception => ReportError("remove that downloaded item", exception));

            _autoInstall.JobUpdated += OnJobUpdated;
        }

        public ObservableCollection<DownloadedItemViewModel> Items { get; private set; }

        /// <summary>
        /// Set by the composition root. Opens the in-window install setup card
        /// and returns the confirmed choices, or null when cancelled.
        /// </summary>
        public Func<InstallSetupRequest, Task<InstallSetupResult>> InstallSetupProvider { get; set; }

        /// <summary>
        /// Optional folder picker used by "Add folder". When null the shared
        /// dialog service is used; tests can replace it with a stub.
        /// </summary>
        public Func<string> FolderPickerProvider { get; set; }

        /// <summary>
        /// Set by the composition root. Called when an install job actually
        /// started so the shell can bring the Downloaded files tab forward.
        /// </summary>
        public Action<DownloadedItemViewModel> InstallStartedHandler { get; set; }

        /// <summary>
        /// Optional replacement for launching an installed game. Tests set
        /// this so pressing Play never starts a real process.
        /// </summary>
        public Action<string> GameLauncher { get; set; }

        public RelayCommand OpenFolderCommand { get; private set; }
        public AsyncRelayCommand InstallCommand { get; private set; }
        public RelayCommand PlayCommand { get; private set; }
        public RelayCommand RunInstallerCommand { get; private set; }
        public RelayCommand CancelInstallCommand { get; private set; }
        public RelayCommand OpenLogCommand { get; private set; }
        public AsyncRelayCommand AddFolderCommand { get; private set; }
        public AsyncRelayCommand RemoveCommand { get; private set; }

        public bool HasItems
        {
            get { return Items.Count > 0; }
        }

        public bool IsEmpty
        {
            get { return Items.Count == 0; }
        }

        /// <summary>
        /// True while any item is queued or installing. Closing the window
        /// asks for confirmation in that state.
        /// </summary>
        public bool HasActiveInstalls
        {
            get { return ActiveInstallCount > 0; }
        }

        public int ActiveInstallCount
        {
            get
            {
                var count = 0;
                foreach (var item in Items)
                {
                    if (item.IsBusy)
                    {
                        count++;
                    }
                }

                return count;
            }
        }

        public List<string> GetActiveInstallTitles()
        {
            var titles = new List<string>();
            foreach (var item in Items)
            {
                if (item.IsBusy)
                {
                    titles.Add(item.Title);
                }
            }

            return titles;
        }

        /// <summary>
        /// Clears saved log file references whose files no longer exist (for
        /// example after "Clear all logs" in Settings) and refreshes the
        /// affected cards. Returns how many stale references were removed.
        /// </summary>
        public int RefreshLogAvailability()
        {
            var cleared = 0;
            foreach (var item in Items)
            {
                var record = item.Record;
                var dirty = false;
                if (!string.IsNullOrWhiteSpace(record.InstallerLogPath) && !FileExistsSafe(record.InstallerLogPath))
                {
                    record.InstallerLogPath = null;
                    dirty = true;
                    cleared++;
                }

                if (!string.IsNullOrWhiteSpace(record.HelperLogPath) && !FileExistsSafe(record.HelperLogPath))
                {
                    record.HelperLogPath = null;
                    dirty = true;
                    cleared++;
                }

                if (dirty)
                {
                    item.Refresh();
                }
            }

            if (cleared > 0)
            {
                Save();
                RaiseCommandStates();
            }

            return cleared;
        }

        public string CountText
        {
            get
            {
                var text = Items.Count == 1 ? "1 item" : Items.Count + " items";
                var installing = 0;
                foreach (var item in Items)
                {
                    if (item.IsBusy)
                    {
                        installing++;
                    }
                }

                if (installing > 0)
                {
                    text += "  ·  " + installing + " installing";
                }

                return text;
            }
        }

        public void Load()
        {
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            Items.Clear();
            _itemsById.Clear();

            IReadOnlyList<DownloadedItemRecord> records;
            try
            {
                records = _store.Load();
            }
            catch (Exception exception)
            {
                _logger.Error("Downloaded", "The downloaded files list could not be loaded.", exception);
                records = new List<DownloadedItemRecord>();
            }

            var changed = false;
            foreach (var record in records)
            {
                try
                {
                    if (ReconcileInstaller(record, null))
                    {
                        changed = true;
                    }

                    AddItem(new DownloadedItemViewModel(record), false);
                }
                catch (Exception exception)
                {
                    _logger.Warn("Downloaded", "A downloaded item could not be restored.", exception);
                }
            }

            NotifyCounts();
            RaiseCommandStates();
            if (changed)
            {
                Save();
            }
        }

        /// <summary>
        /// Number of downloads that currently have a pre-authorized elevated
        /// helper waiting for the download to finish.
        /// </summary>
        public int PendingAutoInstallCount
        {
            get
            {
                lock (_pendingGate)
                {
                    return _pendingAutoInstalls.Count;
                }
            }
        }

        public bool HasPendingAutoInstallAuthorization(DownloadEntryViewModel entry)
        {
            if (entry == null)
            {
                return false;
            }

            lock (_pendingGate)
            {
                return _pendingAutoInstalls.ContainsKey(entry);
            }
        }

        /// <summary>
        /// True when a waiting helper was already attempted for this transfer
        /// (accepted or not). The transfer refresh does not retry the prompt;
        /// clearing the transfer's failure/removal state or cancelling its
        /// authorization allows a later attempt.
        /// </summary>
        public bool HasAttemptedAutoInstallAuthorization(DownloadEntryViewModel entry)
        {
            if (entry == null)
            {
                return false;
            }

            lock (_pendingGate)
            {
                return _preauthAttempted.Contains(entry);
            }
        }

        /// <summary>
        /// Keeps pre-authorized helpers in step with the transfer queue. An
        /// active download with Auto installation ON gets its waiting helper
        /// (and therefore the single UAC prompt) as soon as it starts; a
        /// waiting helper is cancelled when its transfer was removed from the
        /// queue or failed before completing.
        /// </summary>
        public void SyncAutoInstallAuthorizations(IEnumerable<DownloadEntryViewModel> entries)
        {
            if (_shutdown)
            {
                return;
            }

            var active = new List<DownloadEntryViewModel>();
            var activeSet = new HashSet<DownloadEntryViewModel>();
            if (entries != null)
            {
                foreach (var entry in entries)
                {
                    if (entry != null && activeSet.Add(entry))
                    {
                        active.Add(entry);
                    }
                }
            }

            List<PendingAutoInstall> abandoned = null;
            lock (_pendingGate)
            {
                if (_pendingAutoInstalls.Count > 0)
                {
                    foreach (var pending in _pendingAutoInstalls.Values.ToList())
                    {
                        var entry = pending.Entry;
                        if (entry == null
                            || !activeSet.Contains(entry)
                            || ShouldAbandonPending(entry))
                        {
                            if (abandoned == null)
                            {
                                abandoned = new List<PendingAutoInstall>();
                            }

                            abandoned.Add(pending);
                            if (entry != null)
                            {
                                _pendingAutoInstalls.Remove(entry);
                                if (pending.Handler != null)
                                {
                                    entry.PropertyChanged -= pending.Handler;
                                    pending.Handler = null;
                                }
                            }
                        }
                    }
                }

                if (_preauthAttempted.Count > 0)
                {
                    _preauthAttempted.RemoveWhere(
                        entry => entry == null
                            || !activeSet.Contains(entry)
                            || ShouldForgetAttempt(entry));
                }
            }

            if (abandoned != null)
            {
                foreach (var pending in abandoned)
                {
                    CancelPendingJob(pending.JobId, "the download is no longer active");
                }
            }

            foreach (var entry in active)
            {
                if (_shutdown)
                {
                    break;
                }

                bool hasPending;
                lock (_pendingGate)
                {
                    hasPending = _pendingAutoInstalls.ContainsKey(entry);
                }

                if (!hasPending)
                {
                    BeginAutoInstallAuthorization(entry);
                }
            }
        }

        private static bool IsPreauthEligible(DownloadEntryViewModel entry)
        {
            // A restored row that has not been re-attached to its live
            // transfer yet, a transfer the user paused, and a transfer parked
            // by the download schedule have not started: the helper is only
            // launched once the transfer actually starts or resumes.
            if (entry == null
                || entry.IsPendingRestore
                || entry.UserPaused
                || !entry.AutoInstall
                || entry.IsScheduled)
            {
                return false;
            }

            var state = entry.State;
            if (state != TorrentTransferState.Starting
                && state != TorrentTransferState.Downloading
                && state != TorrentTransferState.Verifying
                && state != TorrentTransferState.Paused)
            {
                return false;
            }

            var options = entry.InstallOptions;
            return options != null && options.UacAcknowledged;
        }

        /// <summary>
        /// Launches the elevated helper in waiting mode as soon as a download
        /// with Auto installation ON starts, so the Windows administrator
        /// prompt is shown once up front. The helper waits until
        /// <see cref="RegisterCompletedDownload"/> releases it with the
        /// resolved install request, so installation begins the moment the
        /// download completes with no second UAC prompt. Returns false when
        /// no helper was started (Auto installation OFF, scheduled transfer,
        /// UAC not acknowledged, or the prompt was cancelled); the normal
        /// completion flow then asks again when the download finishes.
        /// </summary>
        public bool BeginAutoInstallAuthorization(DownloadEntryViewModel entry)
        {
            if (entry == null || _shutdown)
            {
                return false;
            }

            lock (_pendingGate)
            {
                if (_pendingAutoInstalls.ContainsKey(entry)
                    || _preauthAttempted.Contains(entry)
                    || !IsPreauthEligible(entry))
                {
                    return false;
                }

                // Mark before launching so a failed or cancelled prompt is not
                // retried on every transfer refresh.
                _preauthAttempted.Add(entry);
            }

            var options = entry.InstallOptions;
            AutoInstallStartResult result;
            try
            {
                result = _autoInstall.BeginWaitingJob(entry.Title, entry.SavePath, options);
            }
            catch (Exception exception)
            {
                _logger.Warn(
                    "Install",
                    "The waiting install helper could not be started for '" + entry.Title + "'.",
                    exception);
                return false;
            }

            if (result == null || !result.Started || string.IsNullOrWhiteSpace(result.JobId))
            {
                // UAC was cancelled or the helper could not launch. The normal
                // completion flow asks again when the download finishes.
                return false;
            }

            var pending = new PendingAutoInstall
            {
                Entry = entry,
                JobId = result.JobId
            };
            pending.Handler = (sender, args) => OnPendingDownloadChanged(entry);
            entry.PropertyChanged += pending.Handler;
            var keep = false;
            lock (_pendingGate)
            {
                if (!_shutdown)
                {
                    _pendingAutoInstalls[entry] = pending;
                    keep = true;
                }
            }

            if (!keep)
            {
                entry.PropertyChanged -= pending.Handler;
                pending.Handler = null;
                CancelPendingJob(result.JobId, "GameDrop is closing");
                return false;
            }

            _logger.Info(
                "Install",
                "Waiting helper " + result.JobId + " prepared for '" + entry.Title + "' before download completion.");
            return true;
        }

        /// <summary>
        /// Cancels a pending pre-authorized helper (download failed, was
        /// removed, or GameDrop is closing). Safe to call when none exists.
        /// </summary>
        public void CancelAutoInstallAuthorization(DownloadEntryViewModel entry)
        {
            if (entry == null)
            {
                return;
            }

            PendingAutoInstall pending;
            lock (_pendingGate)
            {
                _preauthAttempted.Remove(entry);
                _pendingAutoInstalls.TryGetValue(entry, out pending);
                if (pending != null)
                {
                    _pendingAutoInstalls.Remove(entry);
                    if (pending.Handler != null)
                    {
                        entry.PropertyChanged -= pending.Handler;
                        pending.Handler = null;
                    }
                }
            }

            if (pending != null)
            {
                CancelPendingJob(pending.JobId, "the download is no longer active");
            }
        }

        private void OnPendingDownloadChanged(DownloadEntryViewModel entry)
        {
            if (entry == null || _shutdown)
            {
                return;
            }

            // Completed is handled by RegisterCompletedDownload (the transfer
            // list calls it right after marking the entry completed).
            if (entry.State == TorrentTransferState.Failed
                || entry.State == TorrentTransferState.Stopped)
            {
                CancelAutoInstallAuthorization(entry);
            }
        }

        private static bool ShouldAbandonPending(DownloadEntryViewModel entry)
        {
            if (entry == null)
            {
                return true;
            }

            // Scheduled transfers are parked (for example when the download
            // schedule closes the window): the waiting helper is stopped and
            // the transfer asks again when the schedule lets it resume.
            var state = entry.State;
            return state == TorrentTransferState.Failed
                || state == TorrentTransferState.Stopped
                || state == TorrentTransferState.Completed
                || entry.IsScheduled;
        }

        /// <summary>
        /// A manual pause keeps an already waiting helper alive (resuming the
        /// same transfer continues with the approval it already has), but an
        /// attempt that never produced a helper (for example a cancelled UAC
        /// prompt) is forgotten so an explicit pause and resume asks again.
        /// </summary>
        private static bool ShouldForgetAttempt(DownloadEntryViewModel entry)
        {
            return entry == null || ShouldAbandonPending(entry) || entry.UserPaused;
        }

        private PendingAutoInstall TakePendingAutoInstall(DownloadEntryViewModel entry)
        {
            if (entry == null)
            {
                return null;
            }

            lock (_pendingGate)
            {
                PendingAutoInstall pending;
                if (!_pendingAutoInstalls.TryGetValue(entry, out pending))
                {
                    return null;
                }

                _pendingAutoInstalls.Remove(entry);
                if (pending.Handler != null)
                {
                    entry.PropertyChanged -= pending.Handler;
                    pending.Handler = null;
                }

                return pending;
            }
        }

        private void CancelPendingJob(string jobId, string reason)
        {
            if (string.IsNullOrWhiteSpace(jobId))
            {
                return;
            }

            try
            {
                _autoInstall.CancelJob(jobId);
                _logger.Info("Install", "Waiting install helper " + jobId + " cancelled because " + reason + ".");
            }
            catch (Exception exception)
            {
                _logger.Warn("Install", "Waiting install helper " + jobId + " could not be cancelled.", exception);
            }
        }

        /// <summary>
        /// Called as soon as a transfer reaches Completed. The library record
        /// survives removal of the transfer row. Downloads started with Auto
        /// installation ON install right away (using the saved plan or asking
        /// for one); with Auto installation OFF they just wait in the library
        /// until the user presses Install.
        /// </summary>
        public DownloadedItemViewModel RegisterCompletedDownload(DownloadEntryViewModel entry)
        {
            if (entry == null)
            {
                throw new ArgumentNullException(nameof(entry));
            }

            var pendingPreauth = TakePendingAutoInstall(entry);
            var infoHash = (entry.InfoHash ?? string.Empty).Trim();
            string id;
            if (!string.IsNullOrWhiteSpace(infoHash))
            {
                id = "ih:" + infoHash;
            }
            else if (entry.IsDirect)
            {
                // A direct download has no info hash. Key its library record
                // on the URL and final file path so the same transfer always
                // resolves to the same item across launches.
                var url = (entry.MagnetUri ?? string.Empty).Trim();
                var finalPath = !string.IsNullOrWhiteSpace(entry.OutputFilePath)
                    ? entry.OutputFilePath
                    : Path.Combine(entry.SavePath ?? string.Empty, entry.Title ?? string.Empty);
                id = "url:" + ComputeSha256Hex(url + "|" + finalPath);
            }
            else
            {
                id = "dl:" + Guid.NewGuid().ToString("N");
            }

            DownloadedItemViewModel item;
            var isNew = !_itemsById.TryGetValue(id, out item);
            var record = item != null ? item.Record : new DownloadedItemRecord
            {
                Id = id,
                CompletedAt = DateTimeOffset.Now
            };

            var options = entry.InstallOptions;
            var wantAutoInstall = entry.AutoInstall;
            var now = DateTimeOffset.Now;
            record.Title = string.IsNullOrWhiteSpace(entry.Title) ? "Downloaded game" : entry.Title;
            record.Source = DownloadSources.Download;
            record.InfoHash = string.IsNullOrWhiteSpace(infoHash) ? null : infoHash;
            record.MagnetUri = entry.MagnetUri;
            record.SavePath = entry.SavePath;
            record.SizeBytes = entry.SelectedSize > 0 ? entry.SelectedSize : entry.TotalSize;
            record.CompletedAt = now;
            record.UpdatedAt = now;
            record.AutoInstall = wantAutoInstall;

            var selectedPaths = entry.SelectedPaths != null ? entry.SelectedPaths.ToList() : null;
            var detection = GameInstallerDetector.Detect(entry.Title, entry.SavePath, selectedPaths);
            GameInstallerDetector.ApplyToRecord(record, detection);

            if (wantAutoInstall || string.IsNullOrWhiteSpace(record.InstallPath))
            {
                record.InstallPath = string.IsNullOrWhiteSpace(options.InstallPath) ? null : options.InstallPath.Trim();
                record.AllowVisualCpp = options.AllowVisualCpp;
                record.AllowDirectX = options.AllowDirectX;
                record.AllowRuntimes = options.AllowRuntimes || options.AllowVisualCpp || options.AllowDirectX;
                record.UacAcknowledged = options.UacAcknowledged;
                record.LimitMemoryTo2Gb = options.LimitMemoryTo2Gb;
            }

            if (isNew)
            {
                record.InstallStatus = InstallStatus.None;
                record.InstallMessage = null;
                ClearProgress(record);
            }

            if (item == null)
            {
                item = new DownloadedItemViewModel(record);
                AddItem(item, true);
            }
            else
            {
                item.Refresh();
            }

            if (!wantAutoInstall)
            {
                // Auto installation is OFF: the finished download waits
                // quietly in the library until the user presses Install.
                if (pendingPreauth != null)
                {
                    CancelPendingJob(pendingPreauth.JobId, "auto installation is off");
                }

                Save();
                RaiseCommandStates();
                NotifyCounts();
                return item;
            }

            if (!detection.SilentSupported || !FileExistsSafe(detection.InstallerPath))
            {
                if (pendingPreauth != null)
                {
                    CancelPendingJob(pendingPreauth.JobId, "no supported silent installer was found");
                }

                record.InstallStatus = InstallStatus.Failed;
                record.InstallMessage = "Auto install could not start because GameDrop could not find a supported silent installer. Open the folder or use Run installer.";
                ClearProgress(record);
                record.UpdatedAt = DateTimeOffset.Now;
                item.ResetProgressAnimation();
                item.Refresh();
                Save();
                RaiseCommandStates();
                _notifications.Show(
                    "Auto install could not start for \"" + record.Title + "\". Open the folder or use Run installer.",
                    NotificationKind.Warning);
                return item;
            }

            // The elevated helper launched at download start has been waiting
            // for this moment. Hand it the fully resolved request so it starts
            // installing immediately with no second UAC prompt.
            if (pendingPreauth != null && TryAdoptPreauthorizedHelper(item, record, entry, pendingPreauth))
            {
                return item;
            }

            string normalizedPlan;
            if (TryGetSavedPlan(record, out normalizedPlan))
            {
                record.InstallStatus = InstallStatus.Queued;
                record.InstallMessage = "Waiting to start the installer…";
                record.InstallPhase = InstallPhases.Starting;
                record.InstallActivity = "Waiting for administrator permission…";
                record.InstallProgressPercent = null;
                record.InstallBytesWritten = 0;
                record.InstallTotalBytes = null;
                record.InstallSpeedBytesPerSecond = null;
                record.InstallEtaSeconds = null;
                record.InstallElapsedSeconds = 0;
                record.InstalledAt = null;
                record.UpdatedAt = DateTimeOffset.Now;
                item.ResetProgressAnimation();
                item.Refresh();
                Save();
                RaiseCommandStates();

                var launchOptions = new InstallOptions
                {
                    AutoInstall = true,
                    InstallPath = normalizedPlan,
                    AllowVisualCpp = record.AllowVisualCpp,
                    AllowDirectX = record.AllowDirectX,
                    AllowRuntimes = record.AllowRuntimes || record.AllowVisualCpp || record.AllowDirectX,
                    UacAcknowledged = true,
                    LimitMemoryTo2Gb = record.LimitMemoryTo2Gb
                };
                StartInstall(item, launchOptions, true);
                return item;
            }

            // The saved plan is missing or incomplete: ask for it now and
            // start the installer as soon as the user confirms.
            Save();
            RaiseCommandStates();
            _ = CompleteAutoInstallAsync(item);
            return item;
        }

        private bool TryAdoptPreauthorizedHelper(
            DownloadedItemViewModel item,
            DownloadedItemRecord record,
            DownloadEntryViewModel entry,
            PendingAutoInstall pending)
        {
            AutoInstallStartResult result = null;
            try
            {
                result = _autoInstall.AdoptJob(record, entry.InstallOptions, pending.JobId);
            }
            catch (Exception exception)
            {
                _logger.Error("Install", "Waiting helper " + pending.JobId + " could not be released.", exception);
            }

            if (result == null || !result.Started)
            {
                // The waiting helper died or refused the handoff. Stop it so it
                // does not linger, then fall back to the normal completion flow
                // (which may ask for administrator permission again).
                CancelPendingJob(pending.JobId, "the waiting helper could not be released");
                return false;
            }

            record.LastJobId = result.JobId;
            record.InstallStatus = InstallStatus.Running;
            record.InstallMessage = result.Update != null && !string.IsNullOrWhiteSpace(result.Update.Message)
                ? result.Update.Message
                : "Starting the installer…";
            CopyProgress(record, result.Update);
            ApplyLogPaths(record, result.Update);
            record.UpdatedAt = DateTimeOffset.Now;
            RegisterJob(result.JobId, item);
            item.ResetProgressAnimation();
            item.Refresh();
            Save();
            RaiseCommandStates();
            NotifyCounts();
            _notifications.Show("Installing " + record.Title + "…", NotificationKind.Information);

            var handler = InstallStartedHandler;
            if (handler != null)
            {
                try
                {
                    handler(item);
                }
                catch (Exception exception)
                {
                    _logger.Warn("Install", "An install-started listener failed.", exception);
                }
            }

            return true;
        }

        private static string ComputeSha256Hex(string value)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(value ?? string.Empty));
                var builder = new StringBuilder(hash.Length * 2);
                foreach (var b in hash)
                {
                    builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                }

                return builder.ToString();
            }
        }

        /// <summary>
        /// Called after the saved transfer queue has been restored. A helper
        /// that is still running is re-attached; a job interrupted by exit is
        /// marked as failed instead of silently disappearing.
        /// </summary>
        public void ResumePendingJobs()
        {
            if (_shutdown)
            {
                return;
            }

            foreach (var item in Items.ToList())
            {
                var record = item.Record;
                if (record.InstallStatus == InstallStatus.Running)
                {
                    ResumeRunningJob(item);
                }
                else if (record.InstallStatus == InstallStatus.Queued)
                {
                    ResumeQueuedJob(item);
                }
            }
        }

        public void Save()
        {
            _store.Save(Items.Select(item => item.Record).ToList());
        }

        public void Shutdown()
        {
            if (_shutdown)
            {
                return;
            }

            _shutdown = true;
            if (_progressTimer != null)
            {
                _progressTimer.Stop();
            }

            List<PendingAutoInstall> pendingList = null;
            lock (_pendingGate)
            {
                foreach (var pending in _pendingAutoInstalls.Values)
                {
                    var entry = pending.Entry;
                    if (entry != null && pending.Handler != null)
                    {
                        entry.PropertyChanged -= pending.Handler;
                        pending.Handler = null;
                    }

                    if (pendingList == null)
                    {
                        pendingList = new List<PendingAutoInstall>();
                    }

                    pendingList.Add(pending);
                }

                _pendingAutoInstalls.Clear();
                _preauthAttempted.Clear();
            }

            if (pendingList != null)
            {
                foreach (var pending in pendingList)
                {
                    CancelPendingJob(pending.JobId, "GameDrop is closing");
                }
            }

            _autoInstall.JobUpdated -= OnJobUpdated;
            Save();
        }

        private void ResumeRunningJob(DownloadedItemViewModel item)
        {
            var record = item.Record;
            AutoInstallStartResult result;
            try
            {
                result = _autoInstall.ResumeJob(record);
            }
            catch (Exception exception)
            {
                _logger.Warn("Downloaded", "A running install could not be resumed.", exception);
                MarkFailed(item, "The installation could not be resumed: " + exception.Message);
                _notifications.Show(
                    "Install for \"" + record.Title + "\" could not be resumed. Press Install to try again.",
                    NotificationKind.Warning);
                return;
            }

            if (result.Update != null && (result.Update.IsTerminal || !result.Started))
            {
                ApplyJobUpdate(item, result.Update);
                return;
            }

            if (result.Started && result.Update != null)
            {
                record.InstallStatus = InstallStatus.Running;
                record.InstallMessage = !string.IsNullOrWhiteSpace(result.Update.Message)
                    ? result.Update.Message
                    : "Starting the installer…";
                CopyProgress(record, result.Update);
                ApplyLogPaths(record, result.Update);
                record.UpdatedAt = DateTimeOffset.Now;
                RegisterJob(result.JobId, item);
                item.ResetProgressAnimation();
                item.Refresh();
                Save();
                RaiseCommandStates();
                NotifyCounts();
                return;
            }

            MarkFailed(item, result.Error ?? "The installation was interrupted. Press Install to try again.");
            _notifications.Show(
                "Install for \"" + record.Title + "\" was interrupted. Press Install to try again.",
                NotificationKind.Warning);
        }

        private void ResumeQueuedJob(DownloadedItemViewModel item)
        {
            var record = item.Record;
            var options = new InstallOptions
            {
                AutoInstall = record.AutoInstall,
                InstallPath = record.InstallPath,
                AllowVisualCpp = record.AllowVisualCpp,
                AllowDirectX = record.AllowDirectX,
                AllowRuntimes = record.AllowRuntimes || record.AllowVisualCpp || record.AllowDirectX,
                UacAcknowledged = record.UacAcknowledged,
                LimitMemoryTo2Gb = record.LimitMemoryTo2Gb
            };

            if (!record.SilentSupported || !FileExistsSafe(record.InstallerPath))
            {
                MarkFailed(item, "Install could not start because the installer is no longer available. Open the folder or use Run installer.");
                _notifications.Show(
                    "Install could not start for \"" + record.Title + "\" because the installer is missing.",
                    NotificationKind.Warning);
                return;
            }

            StartInstall(item, options, false);
        }

        /// <summary>
        /// Completion flow for downloads started with Auto installation ON
        /// whose saved install plan was missing or invalid: shows the install
        /// setup card, then starts the installer on confirm. Cancelling leaves
        /// the game ready in the library.
        /// </summary>
        private async Task CompleteAutoInstallAsync(DownloadedItemViewModel item)
        {
            if (item == null || _shutdown)
            {
                return;
            }

            var record = item.Record;
            var provider = InstallSetupProvider;
            if (provider == null)
            {
                record.InstallStatus = InstallStatus.None;
                record.InstallMessage = "Installation skipped. Press Install when you're ready.";
                ClearProgress(record);
                record.InstalledAt = null;
                record.UpdatedAt = DateTimeOffset.Now;
                item.Refresh();
                Save();
                RaiseCommandStates();
                _notifications.Show(
                    "Auto install could not show the install setup for \"" + record.Title + "\". It is waiting in Downloaded files when you're ready.",
                    NotificationKind.Information);
                return;
            }

            InstallSetupResult setup;
            try
            {
                setup = await provider(BuildSetupRequest(record, true));
            }
            catch (Exception exception)
            {
                ReportError("open the install setup", exception);
                return;
            }

            if (_shutdown || !Items.Contains(item))
            {
                return;
            }

            if (setup == null)
            {
                record.InstallStatus = InstallStatus.None;
                record.InstallMessage = "Installation skipped. Press Install when you're ready.";
                record.UacAcknowledged = false;
                record.InstalledAt = null;
                ClearProgress(record);
                record.UpdatedAt = DateTimeOffset.Now;
                item.Refresh();
                Save();
                RaiseCommandStates();
                NotifyCounts();
                _notifications.Show(
                    "Auto install skipped for \"" + record.Title + "\". Press Install in Downloaded files when you're ready.",
                    NotificationKind.Information);
                return;
            }

            var options = new InstallOptions
            {
                AutoInstall = true,
                InstallPath = setup.InstallPath,
                AllowVisualCpp = setup.AllowVisualCpp,
                AllowDirectX = setup.AllowDirectX,
                AllowRuntimes = setup.AllowRuntimes,
                UacAcknowledged = setup.UacAcknowledged,
                LimitMemoryTo2Gb = setup.LimitMemoryTo2Gb
            };
            StartInstall(item, options, true);
        }

        /// <summary>
        /// Install button on a Downloaded files card: collect the install
        /// folder and options, then start the installation.
        /// </summary>
        private async Task InstallAsync(object parameter)
        {
            var item = parameter as DownloadedItemViewModel;
            if (item == null || _shutdown)
            {
                return;
            }

            if (item.Record.InstallStatus == InstallStatus.Running)
            {
                _notifications.Show("That installation is already running.", NotificationKind.Information);
                return;
            }

            if (item.IsBusy)
            {
                return;
            }

            if (ReconcileInstaller(item.Record, null))
            {
                item.Refresh();
                Save();
                RaiseCommandStates();
            }

            if (!item.Record.SilentSupported || !FileExistsSafe(item.Record.InstallerPath))
            {
                _notifications.Show(
                    "No supported silent installer is available for that item. Use Run installer or open the folder.",
                    NotificationKind.Warning);
                RaiseCommandStates();
                return;
            }

            var provider = InstallSetupProvider;
            if (provider == null)
            {
                _notifications.Show("The install setup card is unavailable.", NotificationKind.Warning);
                return;
            }

            InstallSetupResult setup;
            try
            {
                setup = await provider(BuildSetupRequest(item.Record, false));
            }
            catch (Exception exception)
            {
                ReportError("open the install setup", exception);
                return;
            }

            if (setup == null || _shutdown)
            {
                return;
            }

            // The item may have been removed while the setup card was open.
            if (!Items.Contains(item))
            {
                return;
            }

            var options = new InstallOptions
            {
                AutoInstall = item.Record.AutoInstall,
                InstallPath = setup.InstallPath,
                AllowVisualCpp = setup.AllowVisualCpp,
                AllowDirectX = setup.AllowDirectX,
                AllowRuntimes = setup.AllowRuntimes,
                UacAcknowledged = setup.UacAcknowledged,
                LimitMemoryTo2Gb = setup.LimitMemoryTo2Gb
            };
            StartInstall(item, options, false);
        }

        /// <summary>
        /// Adds an already-downloaded repack folder to the library. With Auto
        /// installation ON, a recognized installer starts right after the
        /// user confirms the setup card; with Auto installation OFF, the
        /// folder simply joins the list and waits for Install.
        /// </summary>
        private async Task AddFolderAsync(object parameter)
        {
            if (_shutdown)
            {
                return;
            }

            string picked;
            try
            {
                var picker = FolderPickerProvider;
                if (picker != null)
                {
                    picked = picker();
                }
                else
                {
                    var initial = _preferences.HasCustomDownloadFolder
                        ? _preferences.DefaultDownloadFolder
                        : null;
                    picked = _dialogs.PickFolder(
                        "Add repack folder",
                        "Choose a downloaded repack folder to add to Downloaded files",
                        initial);
                }
            }
            catch (Exception exception)
            {
                ReportError("open the folder picker", exception);
                return;
            }

            if (string.IsNullOrWhiteSpace(picked) || _shutdown)
            {
                return;
            }

            string folderPath;
            string error;
            if (!InstallPathHelper.TryNormalize(picked, out folderPath, out error))
            {
                _notifications.Show(error ?? "Choose a valid folder.", NotificationKind.Warning);
                return;
            }

            if (!DirectoryExistsSafe(folderPath))
            {
                _notifications.Show("That folder does not exist anymore. Pick a folder that contains the downloaded repack.", NotificationKind.Warning);
                return;
            }

            var folderKey = NormalizeFolderKey(folderPath);
            if (FindByFolderKey(folderKey) != null)
            {
                _notifications.Show("That folder is already in Downloaded files.", NotificationKind.Information);
                return;
            }

            var title = Path.GetFileName(folderPath);
            if (string.IsNullOrWhiteSpace(title))
            {
                title = folderPath;
            }

            var record = new DownloadedItemRecord
            {
                Id = "dir:" + Guid.NewGuid().ToString("N"),
                Title = title,
                Source = DownloadSources.Folder,
                SavePath = folderPath,
                CompletedAt = DateTimeOffset.Now,
                UpdatedAt = DateTimeOffset.Now,
                AutoInstall = _preferences.AutoInstallAfterDownload,
                InstallStatus = InstallStatus.None
            };

            InstallerDetection detection;
            long sizeBytes;
            try
            {
                var scan = await Task.Run(() =>
                {
                    var detected = GameInstallerDetector.Detect(title, folderPath, null);
                    var bytes = MeasureFolderBytes(folderPath);
                    return new Tuple<InstallerDetection, long>(detected, bytes);
                });
                detection = scan.Item1;
                sizeBytes = scan.Item2;
            }
            catch (Exception exception)
            {
                _logger.Warn("Downloaded", "The added folder could not be scanned.", exception);
                detection = new InstallerDetection { InstallerKind = InstallerKinds.None };
                sizeBytes = 0;
            }

            if (_shutdown)
            {
                return;
            }

            if (FindByFolderKey(folderKey) != null)
            {
                _notifications.Show("That folder is already in Downloaded files.", NotificationKind.Information);
                return;
            }

            GameInstallerDetector.ApplyToRecord(record, detection);
            record.SizeBytes = sizeBytes > 0 ? sizeBytes : 0;
            record.UpdatedAt = DateTimeOffset.Now;

            var item = new DownloadedItemViewModel(record);
            AddItem(item, true);
            Save();
            RaiseCommandStates();
            _notifications.Show(
                "Added \"" + record.Title + "\" to Downloaded files.",
                NotificationKind.Success);

            if (!_preferences.AutoInstallAfterDownload)
            {
                return;
            }

            if (!record.SilentSupported || !FileExistsSafe(record.InstallerPath))
            {
                _notifications.Show(
                    "No silent installer was recognized in \"" + record.Title + "\". Open the folder or use Run installer.",
                    NotificationKind.Information);
                return;
            }

            var provider = InstallSetupProvider;
            if (provider == null)
            {
                _notifications.Show("The install setup card is unavailable. Press Install when you're ready.", NotificationKind.Warning);
                return;
            }

            InstallSetupResult setup;
            try
            {
                setup = await provider(BuildSetupRequest(record, false));
            }
            catch (Exception exception)
            {
                ReportError("open the install setup", exception);
                return;
            }

            if (_shutdown || !Items.Contains(item))
            {
                return;
            }

            if (setup == null)
            {
                _notifications.Show(
                    "Added \"" + record.Title + "\" to Downloaded files. Press Install when you're ready.",
                    NotificationKind.Information);
                return;
            }

            var options = new InstallOptions
            {
                AutoInstall = true,
                InstallPath = setup.InstallPath,
                AllowVisualCpp = setup.AllowVisualCpp,
                AllowDirectX = setup.AllowDirectX,
                AllowRuntimes = setup.AllowRuntimes,
                UacAcknowledged = setup.UacAcknowledged,
                LimitMemoryTo2Gb = setup.LimitMemoryTo2Gb
            };
            StartInstall(item, options, true);
        }

        private bool StartInstall(DownloadedItemViewModel item, InstallOptions options, bool autoStarted)
        {
            if (item == null || options == null)
            {
                return false;
            }

            var record = item.Record;
            string normalized;
            string pathError;
            if (!InstallPathHelper.TryNormalize(options.InstallPath, out normalized, out pathError))
            {
                MarkFailed(item, pathError ?? "Choose a valid install folder.");
                _notifications.Show(pathError ?? "Choose a valid install folder.", NotificationKind.Warning);
                return false;
            }

            if (InstallPathHelper.IsSameOrInside(normalized, record.SavePath))
            {
                MarkFailed(item, "Choose an install folder outside the download folder.");
                _notifications.Show("Choose an install folder outside the download folder.", NotificationKind.Warning);
                return false;
            }

            if (!record.SilentSupported || !FileExistsSafe(record.InstallerPath))
            {
                MarkFailed(item, "The installer is no longer available in the folder.");
                _notifications.Show(
                    "Install could not start for \"" + record.Title + "\" because the installer is missing.",
                    NotificationKind.Warning);
                return false;
            }

            var launchOptions = options.Clone();
            launchOptions.InstallPath = normalized;

            record.InstallPath = normalized;
            record.AllowVisualCpp = launchOptions.AllowVisualCpp;
            record.AllowDirectX = launchOptions.AllowDirectX;
            record.AllowRuntimes = launchOptions.AllowRuntimes || launchOptions.AllowVisualCpp || launchOptions.AllowDirectX;
            record.UacAcknowledged = launchOptions.UacAcknowledged;
            record.LimitMemoryTo2Gb = launchOptions.LimitMemoryTo2Gb;
            record.Dependencies = null;
            record.DependenciesHandled = false;
            record.InstallStatus = InstallStatus.Queued;
            record.InstallMessage = "Waiting to start the installer…";
            record.InstallPhase = InstallPhases.Starting;
            record.InstallActivity = "Waiting for administrator permission…";
            record.InstallProgressPercent = null;
            record.InstallBytesWritten = 0;
            record.InstallTotalBytes = null;
            record.InstallSpeedBytesPerSecond = null;
            record.InstallEtaSeconds = null;
            record.InstallElapsedSeconds = 0;
            record.InstalledAt = null;
            record.UpdatedAt = DateTimeOffset.Now;
            item.ResetProgressAnimation();
            item.Refresh();
            Save();
            RaiseCommandStates();

            AutoInstallStartResult result;
            try
            {
                result = _autoInstall.BeginJob(record, launchOptions);
            }
            catch (Exception exception)
            {
                _logger.Error("Install", "The installer could not be started for '" + record.Title + "'.", exception);
                MarkFailed(item, "The installer could not be started: " + exception.Message);
                _notifications.Show(
                    "Install could not start for \"" + record.Title + "\". " + exception.Message,
                    NotificationKind.Error);
                return false;
            }

            if (result.Started)
            {
                record.LastJobId = result.JobId;
                record.InstallStatus = InstallStatus.Running;
                record.InstallMessage = result.Update != null && !string.IsNullOrWhiteSpace(result.Update.Message)
                    ? result.Update.Message
                    : "Starting the installer…";
                CopyProgress(record, result.Update);
                ApplyLogPaths(record, result.Update);
                record.UpdatedAt = DateTimeOffset.Now;
                RegisterJob(result.JobId, item);
                item.Refresh();
                Save();
                RaiseCommandStates();
                NotifyCounts();

                if (autoStarted)
                {
                    _notifications.Show("Installing " + record.Title + "…", NotificationKind.Information);
                }

                var handler = InstallStartedHandler;
                if (handler != null)
                {
                    try
                    {
                        handler(item);
                    }
                    catch (Exception exception)
                    {
                        _logger.Warn("Install", "An install-started listener failed.", exception);
                    }
                }

                return true;
            }

            record.LastJobId = result.JobId;
            record.InstallStatus = InstallStatus.Failed;
            record.InstallMessage = string.IsNullOrWhiteSpace(result.Error)
                ? "The installer could not be started."
                : result.Error;
            if (result.UacCancelled)
            {
                record.UacAcknowledged = false;
            }

            ClearProgress(record);
            ApplyLogPaths(record, result.Update);
            record.UpdatedAt = DateTimeOffset.Now;
            RemoveJobForItem(item.Id);
            item.ResetProgressAnimation();
            item.Refresh();
            Save();
            RaiseCommandStates();
            NotifyCounts();
            _notifications.Show(
                record.InstallMessage,
                result.UacCancelled ? NotificationKind.Warning : NotificationKind.Error);
            return false;
        }

        private void OnJobUpdated(object sender, InstallJobUpdate update)
        {
            if (update == null || _shutdown)
            {
                return;
            }

            if (_dispatcher != null && !_dispatcher.CheckAccess())
            {
                try
                {
                    _dispatcher.BeginInvoke(new Action(() => HandleJobUpdate(update)));
                }
                catch (Exception)
                {
                    // The dispatcher may be shutting down.
                }

                return;
            }

            HandleJobUpdate(update);
        }

        private void HandleJobUpdate(InstallJobUpdate update)
        {
            if (_shutdown || update == null)
            {
                return;
            }

            DownloadedItemViewModel item;
            if (!_jobToItem.TryGetValue(update.JobId ?? string.Empty, out item))
            {
                return;
            }

            if (!Items.Contains(item))
            {
                _jobToItem.Remove(update.JobId ?? string.Empty);
                return;
            }

            ApplyJobUpdate(item, update);
        }

        private void ApplyJobUpdate(DownloadedItemViewModel item, InstallJobUpdate update)
        {
            if (item == null || update == null)
            {
                return;
            }

            var record = item.Record;
            var title = record.Title;
            ApplyLogPaths(record, update);

            if (update.IsTerminal)
            {
                CopyDependencies(record, update);
                record.UpdatedAt = DateTimeOffset.Now;
                RemoveJobForItem(item.Id);
                ClearProgress(record);
                if (update.State == InstallJobStates.Succeeded)
                {
                    record.InstallStatus = InstallStatus.Installed;
                    record.InstallMessage = string.IsNullOrWhiteSpace(update.Message)
                        ? "Installation finished successfully."
                        : update.Message;
                    record.InstalledAt = DateTimeOffset.Now;
                    item.ResetProgressAnimation();
                    Save();
                    item.Refresh();
                    RaiseCommandStates();
                    NotifyCounts();
                    _notifications.Show("Installed: " + title, NotificationKind.Success);
                    return;
                }

                if (update.State == InstallJobStates.Cancelled)
                {
                    record.InstallStatus = InstallStatus.Cancelled;
                    record.InstallMessage = string.IsNullOrWhiteSpace(update.Message)
                        ? "Installation cancelled."
                        : update.Message;
                    record.InstalledAt = null;
                    item.ResetProgressAnimation();
                    Save();
                    item.Refresh();
                    RaiseCommandStates();
                    NotifyCounts();
                    _notifications.Show("Install cancelled for \"" + title + "\".", NotificationKind.Information);
                    return;
                }

                record.InstallStatus = InstallStatus.Failed;
                record.InstallMessage = string.IsNullOrWhiteSpace(update.Message)
                    ? "The installation did not finish."
                    : update.Message;
                item.ResetProgressAnimation();
                Save();
                item.Refresh();
                RaiseCommandStates();
                NotifyCounts();
                _notifications.Show(
                    "Install did not finish for \"" + title + "\". " + record.InstallMessage,
                    NotificationKind.Error);
                return;
            }

            var changed = false;
            if (record.InstallStatus != InstallStatus.Running)
            {
                record.InstallStatus = InstallStatus.Running;
                changed = true;
            }

            if (!string.IsNullOrWhiteSpace(update.Message)
                && !string.Equals(record.InstallMessage, update.Message, StringComparison.Ordinal))
            {
                record.InstallMessage = update.Message;
                changed = true;
            }

            if (!string.Equals(record.InstallPhase, update.Phase, StringComparison.Ordinal))
            {
                record.InstallPhase = update.Phase;
                changed = true;
            }

            if (!string.Equals(record.InstallActivity, update.Activity, StringComparison.Ordinal))
            {
                record.InstallActivity = update.Activity;
                changed = true;
            }

            if (record.InstallProgressPercent != update.ProgressPercent)
            {
                record.InstallProgressPercent = update.ProgressPercent;
                changed = true;
            }

            if (record.InstallBytesWritten != update.BytesWritten)
            {
                record.InstallBytesWritten = update.BytesWritten;
                changed = true;
            }

            if (record.InstallTotalBytes != update.TotalBytes)
            {
                record.InstallTotalBytes = update.TotalBytes;
                changed = true;
            }

            if (record.InstallSpeedBytesPerSecond != update.SpeedBytesPerSecond)
            {
                record.InstallSpeedBytesPerSecond = update.SpeedBytesPerSecond;
                changed = true;
            }

            if (record.InstallEtaSeconds != update.EtaSeconds)
            {
                record.InstallEtaSeconds = update.EtaSeconds;
                changed = true;
            }

            if (record.InstallElapsedSeconds != update.ElapsedSeconds)
            {
                record.InstallElapsedSeconds = update.ElapsedSeconds;
                changed = true;
            }

            if (CopyDependencies(record, update))
            {
                changed = true;
            }

            if (changed)
            {
                record.UpdatedAt = DateTimeOffset.Now;
                Save();
                item.Refresh();
                RaiseCommandStates();
                NotifyCounts();
            }
        }

        private void MarkFailed(DownloadedItemViewModel item, string message)
        {
            if (item == null)
            {
                return;
            }

            var record = item.Record;
            record.InstallStatus = InstallStatus.Failed;
            record.InstallMessage = message;
            ClearProgress(record);
            record.UpdatedAt = DateTimeOffset.Now;
            RemoveJobForItem(item.Id);
            item.ResetProgressAnimation();
            item.Refresh();
            Save();
            RaiseCommandStates();
            NotifyCounts();
        }

        /// <summary>
        /// Cancels a queued or running installation. A queued item is marked
        /// cancelled right away; a running install is cancelled through the
        /// elevated helper, which stops the installer and its child processes.
        /// If no helper job is still tracked for the item, it is marked
        /// cancelled immediately.
        /// </summary>
        private void CancelInstall(DownloadedItemViewModel item)
        {
            if (item == null || _shutdown)
            {
                return;
            }

            var record = item.Record;
            if (!item.IsBusy)
            {
                return;
            }

            if (record.InstallStatus == InstallStatus.Queued)
            {
                MarkCancelled(item);
                return;
            }

            var jobId = GetActiveJobId(item);
            var requested = false;
            if (!string.IsNullOrWhiteSpace(jobId))
            {
                try
                {
                    requested = _autoInstall.CancelJob(jobId);
                }
                catch (Exception exception)
                {
                    _logger.Warn("Install", "Cancel could not be requested for '" + record.Title + "'.", exception);
                }
            }

            if (!requested)
            {
                MarkCancelled(item);
                return;
            }

            // CancelJob raises an immediate update through JobUpdated; set
            // the cancelling state here as well so the click always has
            // visible feedback even if the listener was not attached yet.
            record.InstallMessage = AutoInstallService.CancellingMessage;
            record.InstallPhase = InstallPhases.Cancelling;
            record.InstallActivity = "Stopping the installer…";
            record.InstallSpeedBytesPerSecond = null;
            record.InstallEtaSeconds = null;
            record.UpdatedAt = DateTimeOffset.Now;
            item.Refresh();
            Save();
            RaiseCommandStates();
            NotifyCounts();
        }

        private void MarkCancelled(DownloadedItemViewModel item)
        {
            if (item == null)
            {
                return;
            }

            var record = item.Record;
            record.InstallStatus = InstallStatus.Cancelled;
            record.InstallMessage = "Installation cancelled.";
            record.InstalledAt = null;
            ClearProgress(record);
            record.UpdatedAt = DateTimeOffset.Now;
            RemoveJobForItem(item.Id);
            item.ResetProgressAnimation();
            item.Refresh();
            Save();
            RaiseCommandStates();
            NotifyCounts();
            _notifications.Show(
                "Install cancelled for \"" + record.Title + "\".",
                NotificationKind.Information);
        }

        private string GetActiveJobId(DownloadedItemViewModel item)
        {
            if (item == null)
            {
                return null;
            }

            string jobId;
            if (_itemToJob.TryGetValue(item.Id, out jobId) && !string.IsNullOrWhiteSpace(jobId))
            {
                return jobId;
            }

            return item.Record.LastJobId;
        }

        private async Task RemoveAsync(object parameter)
        {
            var item = parameter as DownloadedItemViewModel;
            if (item == null)
            {
                return;
            }

            if (item.IsBusy)
            {
                _notifications.Show("An installation is running for that item. Cancel it or wait for it to finish before removing it.", NotificationKind.Warning);
                return;
            }

            if (!await _dialogs.ConfirmAsync(
                "Remove from downloaded files",
                "Remove \"" + item.Record.Title + "\" from Downloaded files?\n\n"
                + "GameDrop will only forget this entry and its install status. "
                + "Files in:\n" + item.Record.SavePath + "\nwill not be deleted.",
                "Remove from downloaded files",
                "Keep"))
            {
                return;
            }

            if (!Items.Remove(item))
            {
                return;
            }

            RemoveJobForItem(item.Id);
            _itemsById.Remove(item.Id);
            NotifyCounts();
            Save();
            RaiseCommandStates();
            _notifications.Show(
                "Removed \"" + item.Record.Title + "\" from Downloaded files. Files were not deleted.",
                NotificationKind.Success);
        }

        private void OpenFolder(DownloadedItemViewModel item)
        {
            if (item == null)
            {
                return;
            }

            try
            {
                _dialogs.OpenFolder(item.SavePath);
            }
            catch (Exception exception)
            {
                _logger.Warn("Downloaded", "The download folder could not be opened.", exception);
                _notifications.Show("The download folder could not be opened. " + exception.Message, NotificationKind.Warning);
            }
        }

        /// <summary>
        /// Play button on an installed card: finds the game executable or
        /// shortcut inside the recorded install folder and starts it. Missing
        /// folders or executables produce a clear warning instead of an
        /// exception.
        /// </summary>
        private void Play(DownloadedItemViewModel item)
        {
            if (item == null || _shutdown)
            {
                return;
            }

            if (!item.CanPlay)
            {
                return;
            }

            var record = item.Record;
            if (!DirectoryExistsSafe(record.InstallPath))
            {
                _notifications.Show(
                    "The install folder for \"" + record.Title + "\" was not found at " + record.InstallPath + ". Install the game again to restore it.",
                    NotificationKind.Warning);
                return;
            }

            var target = GameLaunchHelper.FindLaunchTarget(record.InstallPath, record.Title);
            if (string.IsNullOrWhiteSpace(target))
            {
                _notifications.Show(
                    "No game executable was found in " + record.InstallPath + ". Open the folder to check the installation.",
                    NotificationKind.Warning);
                return;
            }

            try
            {
                var launcher = GameLauncher;
                if (launcher != null)
                {
                    launcher(target);
                }
                else
                {
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = target,
                        WorkingDirectory = Path.GetDirectoryName(target) ?? record.InstallPath,
                        UseShellExecute = true
                    };
                    Process.Start(startInfo);
                }

                _notifications.Show("Launching " + record.Title + "…", NotificationKind.Information);
            }
            catch (Exception exception)
            {
                _logger.Warn("Downloaded", "The installed game could not be started for '" + record.Title + "'.", exception);
                _notifications.Show(
                    "GameDrop could not start \"" + record.Title + "\". " + exception.Message,
                    NotificationKind.Error);
            }
        }

        private void RunInstaller(DownloadedItemViewModel item)
        {
            if (item == null)
            {
                return;
            }

            if (ReconcileInstaller(item.Record, null))
            {
                item.Refresh();
                Save();
                RaiseCommandStates();
            }

            var installerPath = item.Record.InstallerPath;
            if (string.IsNullOrWhiteSpace(installerPath) || !FileExistsSafe(installerPath))
            {
                _notifications.Show(
                    "No installer was found in the download folder. Open the folder to see what was downloaded.",
                    NotificationKind.Warning);
                return;
            }

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = installerPath,
                    WorkingDirectory = Path.GetDirectoryName(installerPath),
                    UseShellExecute = true
                };
                Process.Start(startInfo);
                _notifications.Show(
                    "Opened the installer for \"" + item.Record.Title + "\". Follow its steps in the installer window.",
                    NotificationKind.Information);
            }
            catch (Win32Exception exception)
            {
                if (exception.NativeErrorCode == 1223)
                {
                    _notifications.Show(
                        "Administrator permission was not granted. Press Run installer to try again.",
                        NotificationKind.Warning);
                    return;
                }

                _logger.Warn("Downloaded", "The installer could not be opened.", exception);
                _notifications.Show(
                    "The installer could not be opened. " + exception.Message,
                    NotificationKind.Error);
            }
            catch (Exception exception)
            {
                _logger.Warn("Downloaded", "The installer could not be opened.", exception);
                _notifications.Show(
                    "The installer could not be opened. " + exception.Message,
                    NotificationKind.Error);
            }
        }

        private void OpenLog(DownloadedItemViewModel item)
        {
            if (item == null)
            {
                return;
            }

            var path = item.LogPath;
            if (string.IsNullOrWhiteSpace(path))
            {
                _notifications.Show("No install log is available yet.", NotificationKind.Information);
                return;
            }

            try
            {
                _dialogs.OpenFolder(path);
            }
            catch (Exception exception)
            {
                _logger.Warn("Downloaded", "The install log could not be opened.", exception);
                _notifications.Show("The install log could not be opened. " + exception.Message, NotificationKind.Warning);
            }
        }

        private InstallSetupRequest BuildSetupRequest(DownloadedItemRecord record, bool forAutoCompletion)
        {
            var hadPlan = !string.IsNullOrWhiteSpace(record.InstallPath);
            var useEngine = record.IsFitGirl && InstallEngine.IsAvailable;
            string confirmText;
            if (forAutoCompletion)
            {
                confirmText = "Install now";
            }
            else if (record.InstallStatus == InstallStatus.Failed)
            {
                confirmText = "Retry install";
            }
            else
            {
                confirmText = "Install now";
            }

            return new InstallSetupRequest
            {
                Title = record.Title,
                DownloadFolder = record.SavePath,
                DefaultInstallPath = hadPlan
                    ? record.InstallPath
                    : InstallPathHelper.BuildDefaultInstallPath(record.Title, record.SavePath),
                IsBeforeDownload = false,
                IsFitGirl = record.IsFitGirl,
                UseEngine = useEngine,
                ShowComponentChoices = record.IsFitGirl && !useEngine && record.ModernComponents,
                LegacyAutoRedist = record.IsFitGirl && !useEngine && !record.ModernComponents,
                AllowRuntimes = hadPlan ? (record.AllowRuntimes || record.AllowVisualCpp || record.AllowDirectX) : true,
                AllowVisualCpp = hadPlan ? record.AllowVisualCpp : true,
                AllowDirectX = hadPlan ? record.AllowDirectX : true,
                ShowLowMemoryOption = !forAutoCompletion && useEngine && record.InstallStatus == InstallStatus.Failed,
                LimitMemoryTo2Gb = record.LimitMemoryTo2Gb,
                ConfirmText = confirmText
            };
        }

        private static bool TryGetSavedPlan(DownloadedItemRecord record, out string normalizedPath)
        {
            normalizedPath = null;
            if (record == null || !record.UacAcknowledged)
            {
                return false;
            }

            string normalized;
            string error;
            if (!InstallPathHelper.TryNormalize(record.InstallPath, out normalized, out error))
            {
                return false;
            }

            if (InstallPathHelper.IsSameOrInside(normalized, record.SavePath))
            {
                return false;
            }

            normalizedPath = normalized;
            return true;
        }

        private bool ReconcileInstaller(DownloadedItemRecord record, IEnumerable<string> selectedPaths)
        {
            if (record == null)
            {
                return false;
            }

            var hasInstaller = FileExistsSafe(record.InstallerPath);
            var missingKind = string.IsNullOrWhiteSpace(record.InstallerKind)
                || string.Equals(record.InstallerKind, InstallerKinds.None, StringComparison.OrdinalIgnoreCase);
            if (hasInstaller && !missingKind)
            {
                return false;
            }

            var detection = GameInstallerDetector.Detect(record.Title, record.SavePath, selectedPaths);
            var changed = !string.Equals(record.InstallerPath ?? string.Empty, detection.InstallerPath ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(record.InstallerKind ?? InstallerKinds.None, detection.InstallerKind ?? InstallerKinds.None, StringComparison.OrdinalIgnoreCase)
                || record.SilentSupported != detection.SilentSupported
                || record.IsFitGirl != detection.IsFitGirl
                || record.ModernComponents != detection.ModernComponents;
            GameInstallerDetector.ApplyToRecord(record, detection);
            if (changed)
            {
                record.UpdatedAt = DateTimeOffset.Now;
            }

            return changed;
        }

        private static void ApplyLogPaths(DownloadedItemRecord record, InstallJobUpdate update)
        {
            if (record == null || update == null)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(update.InstallerLogPath))
            {
                record.InstallerLogPath = update.InstallerLogPath;
            }

            if (!string.IsNullOrWhiteSpace(update.HelperLogPath))
            {
                record.HelperLogPath = update.HelperLogPath;
            }
        }

        private static void CopyProgress(DownloadedItemRecord record, InstallJobUpdate update)
        {
            if (record == null || update == null)
            {
                return;
            }

            record.InstallPhase = string.IsNullOrWhiteSpace(update.Phase)
                ? InstallPhases.Starting
                : update.Phase.Trim().ToLowerInvariant();
            record.InstallActivity = string.IsNullOrWhiteSpace(update.Activity)
                ? null
                : update.Activity.Trim();
            record.InstallProgressPercent = update.ProgressPercent;
            record.InstallBytesWritten = update.BytesWritten < 0 ? 0 : update.BytesWritten;
            record.InstallTotalBytes = update.TotalBytes;
            record.InstallSpeedBytesPerSecond = update.SpeedBytesPerSecond;
            record.InstallEtaSeconds = update.EtaSeconds;
            record.InstallElapsedSeconds = update.ElapsedSeconds < 0 ? 0 : update.ElapsedSeconds;
            CopyDependencies(record, update);
        }

        private static bool CopyDependencies(DownloadedItemRecord record, InstallJobUpdate update)
        {
            if (record == null || update == null)
            {
                return false;
            }

            var next = update.Dependencies == null || update.Dependencies.Count == 0
                ? null
                : RuntimeDependencyStatus.CloneList(update.Dependencies);
            if (record.DependenciesHandled == update.DependenciesHandled && DependencyListsEqual(record.Dependencies, next))
            {
                return false;
            }

            record.Dependencies = next;
            record.DependenciesHandled = update.DependenciesHandled;
            return true;
        }

        private static bool DependencyListsEqual(List<RuntimeDependencyStatus> left, List<RuntimeDependencyStatus> right)
        {
            var leftCount = left == null ? 0 : left.Count;
            var rightCount = right == null ? 0 : right.Count;
            if (leftCount != rightCount)
            {
                return false;
            }

            for (var index = 0; index < leftCount; index++)
            {
                var a = left[index];
                var b = right[index];
                if (a == null || b == null)
                {
                    if (!ReferenceEquals(a, b))
                    {
                        return false;
                    }

                    continue;
                }

                if (!string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(a.Label, b.Label, StringComparison.Ordinal)
                    || !string.Equals(a.State, b.State, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(a.Message, b.Message, StringComparison.Ordinal)
                    || a.ProgressPercent != b.ProgressPercent)
                {
                    return false;
                }
            }

            return true;
        }

        private static void ClearProgress(DownloadedItemRecord record)
        {
            if (record == null)
            {
                return;
            }

            record.InstallPhase = null;
            record.InstallActivity = null;
            record.InstallProgressPercent = null;
            record.InstallBytesWritten = 0;
            record.InstallTotalBytes = null;
            record.InstallSpeedBytesPerSecond = null;
            record.InstallEtaSeconds = null;
            record.InstallElapsedSeconds = 0;
        }

        private DownloadedItemViewModel FindByFolderKey(string folderKey)
        {
            if (string.IsNullOrEmpty(folderKey))
            {
                return null;
            }

            foreach (var existing in Items)
            {
                if (string.Equals(NormalizeFolderKey(existing.SavePath), folderKey, StringComparison.OrdinalIgnoreCase))
                {
                    return existing;
                }
            }

            return null;
        }

        private static string NormalizeFolderKey(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            try
            {
                var full = Path.GetFullPath(path.Trim());
                var root = Path.GetPathRoot(full) ?? string.Empty;
                return full.Length > root.Length
                    ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    : full;
            }
            catch (Exception)
            {
                return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }

        private static long MeasureFolderBytes(string folder)
        {
            long total = 0;
            var pending = new Stack<string>();
            pending.Push(folder);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                try
                {
                    foreach (var file in Directory.EnumerateFiles(current))
                    {
                        try
                        {
                            total += new FileInfo(file).Length;
                        }
                        catch (Exception)
                        {
                            // Files can vanish or be locked while measuring.
                        }
                    }
                }
                catch (Exception)
                {
                    // Keep whatever was measured so far.
                }

                try
                {
                    foreach (var child in Directory.EnumerateDirectories(current))
                    {
                        try
                        {
                            var attributes = File.GetAttributes(child);
                            if ((attributes & FileAttributes.ReparsePoint) != 0)
                            {
                                continue;
                            }

                            pending.Push(child);
                        }
                        catch (Exception)
                        {
                            // Skip unreadable folders.
                        }
                    }
                }
                catch (Exception)
                {
                    // Keep whatever was measured so far.
                }
            }

            return total;
        }

        private void AddItem(DownloadedItemViewModel item, bool atTop)
        {
            if (atTop)
            {
                Items.Insert(0, item);
            }
            else
            {
                Items.Add(item);
            }

            _itemsById[item.Id] = item;
            NotifyCounts();
        }

        private void RegisterJob(string jobId, DownloadedItemViewModel item)
        {
            if (string.IsNullOrWhiteSpace(jobId) || item == null)
            {
                return;
            }

            RemoveJobForItem(item.Id);
            _jobToItem[jobId] = item;
            _itemToJob[item.Id] = jobId;
        }

        private void RemoveJobForItem(string itemId)
        {
            if (string.IsNullOrWhiteSpace(itemId))
            {
                return;
            }

            string jobId;
            if (_itemToJob.TryGetValue(itemId, out jobId))
            {
                _itemToJob.Remove(itemId);
                if (!string.IsNullOrWhiteSpace(jobId))
                {
                    _jobToItem.Remove(jobId);
                }
            }
        }

        private sealed class PendingAutoInstall
        {
            public DownloadEntryViewModel Entry;
            public string JobId;
            public PropertyChangedEventHandler Handler;
        }

        /// <summary>
        /// Advances the progress animation of every busy item. Called about
        /// every 100 ms by an internal timer while anything is installing;
        /// tests can call it directly with a chosen timestamp.
        /// </summary>
        public void AdvanceProgressAnimations(DateTime utcNow)
        {
            foreach (var item in Items)
            {
                if (item.IsBusy)
                {
                    item.TickProgress(utcNow);
                }
            }
        }

        private void EnsureProgressTimer()
        {
            if (_progressTimer != null)
            {
                return;
            }

            _progressTimer = new DispatcherTimer(DispatcherPriority.Render, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            _progressTimer.Tick += (sender, args) => AdvanceProgressAnimations(DateTime.UtcNow);
        }

        private void UpdateProgressTimer()
        {
            var anyBusy = false;
            foreach (var item in Items)
            {
                if (item.IsBusy)
                {
                    anyBusy = true;
                    break;
                }
            }

            if (anyBusy && !_shutdown)
            {
                EnsureProgressTimer();
                if (!_progressTimer.IsEnabled)
                {
                    _progressTimer.Start();
                }
            }
            else if (_progressTimer != null && _progressTimer.IsEnabled)
            {
                _progressTimer.Stop();
            }
        }

        private void NotifyCounts()
        {
            OnPropertyChanged("HasItems");
            OnPropertyChanged("IsEmpty");
            OnPropertyChanged("CountText");
            OnPropertyChanged("HasActiveInstalls");
            OnPropertyChanged("ActiveInstallCount");
            UpdateProgressTimer();
        }

        private void RaiseCommandStates()
        {
            OpenFolderCommand.RaiseCanExecuteChanged();
            InstallCommand.RaiseCanExecuteChanged();
            PlayCommand.RaiseCanExecuteChanged();
            RunInstallerCommand.RaiseCanExecuteChanged();
            CancelInstallCommand.RaiseCanExecuteChanged();
            OpenLogCommand.RaiseCanExecuteChanged();
            AddFolderCommand.RaiseCanExecuteChanged();
            RemoveCommand.RaiseCanExecuteChanged();
            NotifyCounts();
        }

        private void ReportError(string action, Exception exception)
        {
            _logger.Error("Downloaded", "Could not " + action + ".", exception);
            _notifications.Show(
                "GameDrop could not " + action + ". " + exception.Message,
                NotificationKind.Error);
        }

        private static bool FileExistsSafe(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            try
            {
                return File.Exists(path);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool DirectoryExistsSafe(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            try
            {
                return Directory.Exists(path);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
