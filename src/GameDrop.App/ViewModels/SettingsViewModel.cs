using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using GameDrop.App.Infrastructure;
using GameDrop.App.Services;

namespace GameDrop.App.ViewModels
{
    /// <summary>
    /// Backs the full-window Settings page: download folder, auto installation,
    /// optional download start/stop window, magnet handler and about/privacy.
    /// The navigation category is view state only; every setting still saves
    /// itself as soon as it changes.
    /// </summary>
    public sealed class SettingsViewModel : ObservableObject
    {
        public const string FolderCategory = "folder";
        public const string InstallCategory = "install";
        public const string ScheduleCategory = "schedule";
        public const string MagnetCategory = "magnet";
        public const string AboutCategory = "about";

        private readonly UserPreferencesService _preferences;
        private readonly IDialogService _dialogs;
        private readonly NotificationService _notifications;
        private readonly IAppLogger _logger;
        private readonly Func<DateTimeOffset> _clock;
        private readonly LogMaintenanceService _logMaintenance;
        private readonly UpdateService _updateService;
        private readonly IUpdateInstaller _updateInstaller;
        private readonly Func<bool> _hasActiveInstalls;
        private readonly Action _restartRequested;
        private bool _updateChecking;
        private UpdateCheckResult _latestUpdate;
        private string _updateStatusText = "GameDrop checks GitHub for a newer release when it starts.";
        private bool _updateBannerDismissed;
        private bool _updateInProgress;
        private bool _updateFailed;
        private bool _updateMustUseReleasePage;
        private double _updateProgress;
        private bool _updateProgressIndeterminate;
        private int _logFileCount;
        private long _logTotalBytes;
        private string _logClearFeedback;
        private string _selectedCategory = FolderCategory;
        private string _startTimeText;
        private string _stopTimeText;
        private string _startTimeError;
        private string _stopTimeError;
        private bool _desktopShortcutPresent;

        public SettingsViewModel(
            UserPreferencesService preferences,
            IDialogService dialogs,
            NotificationService notifications,
            IAppLogger logger,
            Func<DateTimeOffset> clock = null,
            LogMaintenanceService logMaintenance = null,
            UpdateService updateService = null,
            IUpdateInstaller updateInstaller = null,
            Func<bool> hasActiveInstalls = null,
            Action restartRequested = null)
        {
            _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
            _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
            _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
            _logger = logger ?? NullAppLogger.Instance;
            _clock = clock ?? (() => DateTimeOffset.Now);
            _logMaintenance = logMaintenance;
            _updateService = updateService ?? new UpdateService(_logger);
            _updateInstaller = updateInstaller;
            _hasActiveInstalls = hasActiveInstalls;
            _restartRequested = restartRequested;
            _startTimeText = FormatOptionalTime(_preferences.DownloadStartMinutes);
            _stopTimeText = FormatOptionalTime(_preferences.DownloadStopMinutes);

            BrowseFolderCommand = new RelayCommand(_ => BrowseFolder());
            UseAutomaticFolderCommand = new RelayCommand(
                _ => UseAutomaticFolder(),
                _ => _preferences.HasCustomDownloadFolder);
            SelectInstallModeCommand = new RelayCommand(SelectInstallMode);
            ClaimMagnetDefaultCommand = new RelayCommand(
                _ => ClaimMagnetDefault(),
                _ => ShowMagnetDefaultHint);
            SelectCategoryCommand = new RelayCommand(
                parameter => SelectCategory(parameter as string),
                parameter => IsKnownCategory(parameter as string));
            ClearLogsCommand = new AsyncRelayCommand(
                ClearLogsAsync,
                () => CanClearLogs,
                exception =>
                {
                    _logger.Warn("Settings", "The logs could not be cleared.", exception);
                    _notifications.Show(
                        "GameDrop could not clear the logs. " + exception.Message,
                        NotificationKind.Error);
                });
            CheckForUpdatesCommand = new AsyncRelayCommand(
                () => CheckForUpdatesAsync(false),
                () => !_updateChecking && !_updateInProgress,
                exception =>
                {
                    _logger.Warn("Settings", "The update check failed.", exception);
                    _updateStatusText = "Couldn't check for updates right now. Try again later.";
                    RaiseUpdateState();
                });
            GetUpdateCommand = new AsyncRelayCommand(
                UpdateNowAsync,
                () => HasUpdateAvailable && !_updateChecking && !_updateInProgress,
                exception =>
                {
                    _logger.Warn("Updates", "The update could not be started.", exception);
                    FailUpdate("The update could not be started: " + exception.Message, true);
                });
            DismissUpdateCommand = new RelayCommand(
                _ => DismissUpdateBanner(),
                _ => ShowUpdateBanner && !_updateInProgress);
            ToggleDesktopShortcutCommand = new RelayCommand(_ => ToggleDesktopShortcut());
            OpenRepositoryCommand = new RelayCommand(_ => OpenRepository());

            _preferences.PreferencesChanged += OnPreferencesChanged;

            RefreshLogSummary();
            RefreshDesktopShortcutState();
            AppVersion = typeof(SettingsViewModel).Assembly.GetName().Version.ToString(3);
        }

        private void OnPreferencesChanged(object sender, EventArgs args)
        {
            RefreshInstallModeState();
            RefreshFolderState();
            RefreshScheduleState();
            RefreshMagnetHandlerState();
        }

        public string SelectedCategory
        {
            get { return _selectedCategory; }
        }

        public bool IsFolderCategorySelected
        {
            get { return string.Equals(_selectedCategory, FolderCategory, StringComparison.Ordinal); }
        }

        public bool IsInstallCategorySelected
        {
            get { return string.Equals(_selectedCategory, InstallCategory, StringComparison.Ordinal); }
        }

        public bool IsScheduleCategorySelected
        {
            get { return string.Equals(_selectedCategory, ScheduleCategory, StringComparison.Ordinal); }
        }

        public bool IsMagnetCategorySelected
        {
            get { return string.Equals(_selectedCategory, MagnetCategory, StringComparison.Ordinal); }
        }

        public bool IsAboutCategorySelected
        {
            get { return string.Equals(_selectedCategory, AboutCategory, StringComparison.Ordinal); }
        }

        public bool HasCustomDownloadFolder
        {
            get { return _preferences.HasCustomDownloadFolder; }
        }

        public bool IsAutoInstallMode
        {
            get { return _preferences.AutoInstallAfterDownload; }
        }

        public bool IsAutoInstallOffMode
        {
            get { return !_preferences.AutoInstallAfterDownload; }
        }

        public string InstallModeBadgeText
        {
            get { return _preferences.AutoInstallAfterDownload ? "On" : "Off"; }
        }

        public string InstallModeDescription
        {
            get
            {
                return _preferences.AutoInstallAfterDownload
                    ? "Auto installation is on: GameDrop asks for the install folder, runtimes and UAC consent when a download starts, then starts the installation as soon as the files are complete. Repack folders you add are installed right away too."
                    : "Auto installation is off: finished downloads wait in Downloaded files. Open that tab and press Install when you are ready to choose the install folder and start the installation.";
            }
        }

        public string DownloadFolderModeText
        {
            get { return _preferences.HasCustomDownloadFolder ? "Custom folder" : "Automatic"; }
        }

        /// <summary>
        /// The folder the next add-torrent dialog will start in.
        /// </summary>
        public string EffectiveDownloadFolder
        {
            get
            {
                try
                {
                    return DownloadFolderResolver.Resolve(_preferences);
                }
                catch (Exception exception)
                {
                    _logger.Warn("Settings", "The effective download folder could not be resolved.", exception);
                    return _preferences.DefaultDownloadFolder ?? string.Empty;
                }
            }
        }

        public string DownloadFolderHint
        {
            get
            {
                return _preferences.HasCustomDownloadFolder
                    ? "New magnet downloads start here. You can still pick a different destination in the add-torrent dialog."
                    : "Automatic picks your Downloads folder when its drive has at least 25 GB free; otherwise it uses the fixed drive with the most free space (GameDrop Downloads).";
            }
        }

        /// <summary>
        /// The magnet handler switch. The switch writes the Windows
        /// association first so a failure never leaves the preference out of
        /// sync with what Windows actually does.
        /// </summary>
        public bool MagnetHandlerEnabled
        {
            get { return _preferences.MagnetHandlerEnabled; }
            set
            {
                if (_preferences.MagnetHandlerEnabled == value)
                {
                    return;
                }

                if (value)
                {
                    if (!MagnetProtocolRegistrar.TryRegister(_logger))
                    {
                        var reason = MagnetProtocolRegistrar.LastError;
                        _notifications.Show(
                            "GameDrop could not take over magnet links."
                            + (string.IsNullOrWhiteSpace(reason) ? " Check the log for details." : " " + reason),
                            NotificationKind.Error);
                        OnPropertyChanged();
                        RefreshMagnetHandlerState();
                        return;
                    }

                    _preferences.MagnetHandlerEnabled = true;
                    OnPropertyChanged();
                    RefreshMagnetHandlerState();

                    if (MagnetProtocolRegistrar.IsDefaultHandler())
                    {
                        _notifications.Show("Magnet links now open in GameDrop.", NotificationKind.Success);
                    }
                    else
                    {
                        var current = MagnetProtocolRegistrar.GetCurrentHandlerName() ?? "another app";
                        _notifications.Show(
                            "GameDrop is on, but Windows still opens magnet links with "
                            + current + ". Choose Use GameDrop below to switch.",
                            NotificationKind.Information);
                    }

                    return;
                }

                var wasDefault = MagnetProtocolRegistrar.IsDefaultHandler();
                if (!MagnetProtocolRegistrar.Unregister(_logger))
                {
                    var reason = MagnetProtocolRegistrar.LastError;
                    _notifications.Show(
                        "GameDrop could not turn off magnet handling."
                        + (string.IsNullOrWhiteSpace(reason) ? " Check the log for details." : " " + reason),
                        NotificationKind.Error);
                    OnPropertyChanged();
                    RefreshMagnetHandlerState();
                    return;
                }

                _preferences.MagnetHandlerEnabled = false;
                OnPropertyChanged();
                RefreshMagnetHandlerState();

                _notifications.Show(
                    wasDefault
                        ? "Magnet handling is off. Windows will ask which app to use the next time you open a magnet link."
                        : "Magnet handling is off.",
                    NotificationKind.Information);
            }
        }

        public string MagnetHandlerBadgeText
        {
            get { return _preferences.MagnetHandlerEnabled ? "On" : "Off"; }
        }

        public string MagnetHandlerStatus
        {
            get
            {
                if (!_preferences.MagnetHandlerEnabled)
                {
                    return "Off. Magnet links are left to Windows.";
                }

                if (MagnetProtocolRegistrar.IsDefaultHandler())
                {
                    return "On. Magnet links open in GameDrop.";
                }

                var current = MagnetProtocolRegistrar.GetCurrentHandlerName();
                return string.IsNullOrWhiteSpace(current)
                    ? "On, but no app currently owns magnet links on this account."
                    : "On, but " + current + " currently owns magnet links.";
            }
        }

        public bool ShowMagnetDefaultHint
        {
            get
            {
                return _preferences.MagnetHandlerEnabled
                    && !MagnetProtocolRegistrar.IsDefaultHandler();
            }
        }

        /// <summary>
        /// Master switch for scheduled downloads. Off means "doesn't care":
        /// no time restriction. Ticking it unlocks the optional start and stop
        /// time boxes. Auto-saved immediately.
        /// </summary>
        public bool DownloadScheduleEnabled
        {
            get { return _preferences.DownloadScheduleEnabled; }
            set
            {
                if (_preferences.DownloadScheduleEnabled == value)
                {
                    return;
                }

                if (!value)
                {
                    // Leaving the schedule off locks the boxes and discards any
                    // half-typed text; the saved values come back when unlocked.
                    ResetStartTimeText();
                    ResetStopTimeText();
                }
                else
                {
                    StartTimeError = null;
                    StopTimeError = null;
                }

                _preferences.DownloadScheduleEnabled = value;
                RefreshScheduleState();
            }
        }

        /// <summary>
        /// True when the schedule is ticked and the start/stop boxes are
        /// unlocked. Both boxes may still be left blank.
        /// </summary>
        public bool IsScheduleEditable
        {
            get { return _preferences.DownloadScheduleEnabled; }
        }

        public string DownloadScheduleSwitchHint
        {
            get
            {
                return _preferences.DownloadScheduleEnabled
                    ? "Choose when downloads may run. Set a start time, a stop time, or both. Leave either box blank if you do not need it."
                    : "Downloads are never held back. Tick the switch to unlock the start and stop times.";
            }
        }

        /// <summary>
        /// Start time text in 24-hour HH:mm form. Blank is allowed and means
        /// "no start time". Valid values save as soon as they parse; invalid
        /// text shows an inline error and leaves the saved value untouched.
        /// </summary>
        public string StartTimeText
        {
            get { return _startTimeText; }
            set
            {
                var next = value ?? string.Empty;
                if (!_preferences.DownloadScheduleEnabled)
                {
                    ResetStartTimeText();
                    return;
                }

                if (string.Equals(_startTimeText, next, StringComparison.Ordinal))
                {
                    return;
                }

                _startTimeText = next;
                OnPropertyChanged();
                ApplyStartTimeText();
            }
        }

        public string StartTimeError
        {
            get { return _startTimeError; }
            private set
            {
                if (SetProperty(ref _startTimeError, value))
                {
                    OnPropertyChanged("HasStartTimeError");
                }
            }
        }

        public bool HasStartTimeError
        {
            get { return !string.IsNullOrWhiteSpace(_startTimeError); }
        }

        /// <summary>
        /// Stop time text in 24-hour HH:mm form. Blank is allowed and means
        /// "no stop time". Valid values save as soon as they parse; invalid
        /// text shows an inline error and leaves the saved value untouched.
        /// </summary>
        public string StopTimeText
        {
            get { return _stopTimeText; }
            set
            {
                var next = value ?? string.Empty;
                if (!_preferences.DownloadScheduleEnabled)
                {
                    ResetStopTimeText();
                    return;
                }

                if (string.Equals(_stopTimeText, next, StringComparison.Ordinal))
                {
                    return;
                }

                _stopTimeText = next;
                OnPropertyChanged();
                ApplyStopTimeText();
            }
        }

        public string StopTimeError
        {
            get { return _stopTimeError; }
            private set
            {
                if (SetProperty(ref _stopTimeError, value))
                {
                    OnPropertyChanged("HasStopTimeError");
                }
            }
        }

        public bool HasStopTimeError
        {
            get { return !string.IsNullOrWhiteSpace(_stopTimeError); }
        }

        public string ScheduleBadgeText
        {
            get { return DownloadSchedule.FormatBadge(_preferences); }
        }

        public string DownloadScheduleDescription
        {
            get { return DownloadSchedule.DescribeRule(_preferences); }
        }

        public string ScheduleStatusText
        {
            get { return DownloadSchedule.DescribeStatus(_preferences, _clock()); }
        }

        public string AppVersion { get; private set; }

        // ===== Updates =====

        public bool IsCheckingForUpdates
        {
            get { return _updateChecking; }
        }

        public bool HasUpdateAvailable
        {
            get { return _latestUpdate != null; }
        }

        /// <summary>
        /// True while the in-app updater is downloading, verifying, unpacking
        /// or handing off to its apply helper.
        /// </summary>
        public bool IsUpdating
        {
            get { return _updateInProgress; }
        }

        /// <summary>Download/apply progress from 0 to 100 while updating.</summary>
        public double UpdateProgress
        {
            get { return _updateProgress; }
        }

        public bool UpdateProgressIndeterminate
        {
            get { return _updateProgressIndeterminate; }
        }

        /// <summary>
        /// True when pressing the update action downloads and installs the
        /// next version in place. False when the release has no portable ZIP
        /// asset or the app folder cannot be updated, in which case the action
        /// opens the release page instead.
        /// </summary>
        public bool CanInstallUpdate
        {
            get
            {
                return _latestUpdate != null
                    && _latestUpdate.CanInstallUpdate
                    && _updateInstaller != null
                    && !_updateMustUseReleasePage;
            }
        }

        public bool HasUpdateError
        {
            get { return _updateFailed; }
        }

        /// <summary>
        /// True while an update is available and the user has not dismissed
        /// the top-of-window banner for this session.
        /// </summary>
        public bool ShowUpdateBanner
        {
            get { return _latestUpdate != null && !_updateBannerDismissed; }
        }

        public string UpdateStatusText
        {
            get { return _updateStatusText; }
        }

        public string UpdateBannerText
        {
            get
            {
                if (_updateInProgress)
                {
                    return _updateStatusText;
                }

                var update = _latestUpdate;
                return update == null
                    ? string.Empty
                    : "GameDrop " + update.LatestVersion + " is available — you're on " + AppVersion + ".";
            }
        }

        public string UpdateActionText
        {
            get
            {
                var update = _latestUpdate;
                if (update == null)
                {
                    return "Open release page";
                }

                if (_updateInProgress)
                {
                    return "Updating…";
                }

                return CanInstallUpdate ? "Update now" : "Open release page";
            }
        }

        public string UpdateReleaseUrl
        {
            get { return _latestUpdate == null ? string.Empty : _latestUpdate.ReleaseUrl; }
        }

        /// <summary>Public GitHub repository that hosts GameDrop's source and releases.</summary>
        public string RepositoryUrl
        {
            get { return _updateService.RepositoryUrl; }
        }

        public string RepositoryLabel
        {
            get { return _updateService.RepositorySlug; }
        }

        // ===== Desktop shortcut =====

        public bool DesktopShortcutPresent
        {
            get { return _desktopShortcutPresent; }
        }

        public string DesktopShortcutStatus
        {
            get
            {
                return _desktopShortcutPresent
                    ? "GameDrop.lnk is on your desktop."
                    : "No GameDrop shortcut on your desktop yet.";
            }
        }

        public string DesktopShortcutActionText
        {
            get { return _desktopShortcutPresent ? "Remove shortcut" : "Create desktop shortcut"; }
        }

        public void RefreshDesktopShortcutState()
        {
            _desktopShortcutPresent = DesktopShortcutService.Exists();
            RaiseProperties(
                "DesktopShortcutPresent",
                "DesktopShortcutStatus",
                "DesktopShortcutActionText");
        }

        private void ToggleDesktopShortcut()
        {
            if (_desktopShortcutPresent)
            {
                string error;
                if (DesktopShortcutService.TryDelete(out error))
                {
                    _logger.Info("Settings", "Desktop shortcut removed.");
                    RefreshDesktopShortcutState();
                    _notifications.Show("Desktop shortcut removed.", NotificationKind.Success);
                    return;
                }

                _logger.Warn("Settings", "The desktop shortcut could not be removed: " + error);
                _notifications.Show(
                    "GameDrop could not remove the desktop shortcut. " + error,
                    NotificationKind.Warning);
                return;
            }

            string createError;
            if (DesktopShortcutService.TryCreate(out createError))
            {
                _logger.Info(
                    "Settings",
                    "Desktop shortcut created at " + DesktopShortcutService.GetShortcutPath() + ".");
                RefreshDesktopShortcutState();
                _notifications.Show("Desktop shortcut created on your desktop.", NotificationKind.Success);
                return;
            }

            _logger.Warn("Settings", "The desktop shortcut could not be created: " + createError);
            _notifications.Show(
                "GameDrop could not create the desktop shortcut. " + createError,
                NotificationKind.Warning);
        }

        private void OpenRepository()
        {
            var url = _updateService.RepositoryUrl;
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception exception)
            {
                _logger.Warn("Settings", "The repository link could not be opened.", exception);
                _notifications.Show("GameDrop could not open " + url + ".", NotificationKind.Warning);
            }
        }

        /// <summary>
        /// Checks GitHub Releases for a newer version. Silent checks (run at
        /// startup) never notify or overwrite the idle status on failure.
        /// </summary>
        public async Task CheckForUpdatesAsync(bool silent)
        {
            if (_updateChecking || _updateInProgress)
            {
                return;
            }

            _updateChecking = true;
            if (!silent)
            {
                _updateStatusText = "Checking GitHub for updates…";
            }

            RaiseUpdateState();
            try
            {
                var result = await _updateService.CheckAsync().ConfigureAwait(true);
                var keepReleaseFallback = _updateFailed && _updateMustUseReleasePage;
                if (result.IsUpdateAvailable)
                {
                    _latestUpdate = result;
                    _updateBannerDismissed = false;
                    _updateFailed = false;
                    _updateMustUseReleasePage = keepReleaseFallback;
                    _updateProgress = 0;
                    _updateProgressIndeterminate = false;
                    _updateStatusText = CanInstallUpdate
                        ? "Version " + result.LatestVersion
                            + " is available. Press Update now to download and install it — GameDrop will restart itself."
                        : "Version " + result.LatestVersion
                            + " is available on GitHub. You are on version " + AppVersion + ".";
                    _logger.Info(
                        "Updates",
                        "Update available: " + result.LatestVersion + " (current " + AppVersion + ").");
                }
                else
                {
                    _latestUpdate = null;
                    _updateFailed = false;
                    _updateMustUseReleasePage = false;
                    _updateProgress = 0;
                    _updateProgressIndeterminate = false;
                    if (result.Succeeded)
                    {
                        _updateStatusText = "You are up to date on version " + AppVersion + ".";
                    }
                    else if (!silent)
                    {
                        _updateStatusText = "Couldn't check for updates right now. " + result.ErrorMessage;
                    }
                    else
                    {
                        _updateStatusText = "GameDrop checks GitHub for a newer release when it starts.";
                    }
                }

                if (!silent)
                {
                    if (result.IsUpdateAvailable)
                    {
                        _notifications.Show(
                            "GameDrop " + result.LatestVersion + " is available. Open Settings to get it.",
                            NotificationKind.Information);
                    }
                    else if (result.Succeeded)
                    {
                        _notifications.Show(
                            "GameDrop is up to date on version " + AppVersion + ".",
                            NotificationKind.Success);
                    }
                    else
                    {
                        _notifications.Show(
                            "Couldn't check for updates right now. " + result.ErrorMessage,
                            NotificationKind.Warning);
                    }
                }
            }
            catch (Exception exception)
            {
                _logger.Warn("Settings", "The update check failed.", exception);
                if (!silent)
                {
                    _updateStatusText = "Couldn't check for updates right now. Try again later.";
                    _notifications.Show(
                        "Couldn't check for updates right now. Try again later.",
                        NotificationKind.Warning);
                }
            }
            finally
            {
                _updateChecking = false;
                RaiseUpdateState();
            }
        }

        /// <summary>
        /// Shows the note the update helper left for this launch, for example
        /// a success toast after GameDrop restarted or the reason the last
        /// update could not be installed. Call once after the window is shown.
        /// </summary>
        public void HandlePreviousUpdateResult()
        {
            if (_updateInstaller == null)
            {
                return;
            }

            UpdateApplyResult result;
            try
            {
                result = _updateInstaller.ConsumeLastResult();
            }
            catch (Exception exception)
            {
                _logger.Warn("Updates", "The previous update result could not be read.", exception);
                return;
            }

            if (result == null)
            {
                return;
            }

            if (result.Succeeded)
            {
                _updateFailed = false;
                _updateMustUseReleasePage = false;
                var versionText = string.IsNullOrWhiteSpace(result.Version)
                    ? "the latest version"
                    : result.Version;
                _updateStatusText = "GameDrop was updated to version " + versionText + ".";
                _logger.Info("Updates", "GameDrop was updated to version " + versionText + ".");
                _notifications.Show(
                    "GameDrop updated to version " + versionText + ".",
                    NotificationKind.Success);
                RaiseUpdateState();
                return;
            }

            _updateFailed = true;
            _updateMustUseReleasePage = result.UseReleasePage;
            _updateProgress = 0;
            _updateProgressIndeterminate = false;
            _updateStatusText = string.IsNullOrWhiteSpace(result.Message)
                ? "The last update could not be installed. Press Open release page to download it manually."
                : result.Message;
            _logger.Warn("Updates", "The last update failed: " + _updateStatusText);
            _notifications.Show(_updateStatusText, NotificationKind.Warning);
            RaiseUpdateState();
        }

        private async Task UpdateNowAsync()
        {
            var update = _latestUpdate;
            if (update == null || _updateChecking || _updateInProgress)
            {
                return;
            }

            if (!CanInstallUpdate)
            {
                OpenUpdateUrl();
                return;
            }

            if (_hasActiveInstalls != null && _hasActiveInstalls())
            {
                FailUpdate(
                    "Finish or cancel the running game installation before updating GameDrop, then press Update now again.",
                    false);
                return;
            }

            var blocker = _updateInstaller.ValidateInstallLocation();
            if (!string.IsNullOrWhiteSpace(blocker))
            {
                FailUpdate(blocker, true);
                return;
            }

            _updateInProgress = true;
            _updateFailed = false;
            _updateProgress = 0;
            _updateProgressIndeterminate = true;
            _updateStatusText = "Downloading GameDrop " + update.LatestVersion + "…";
            RaiseUpdateState();

            // Progress callbacks arrive on a worker thread while downloading.
            // Post them back to the UI context captured here when there is one.
            var syncContext = SynchronizationContext.Current;
            Action<UpdateDownloadProgress> progress = value =>
            {
                if (value == null)
                {
                    return;
                }

                if (syncContext != null)
                {
                    syncContext.Post(_ => ApplyUpdateProgress(value), null);
                }
                else
                {
                    ApplyUpdateProgress(value);
                }
            };

            UpdateStagedPackage stage = null;
            try
            {
                var result = await _updateInstaller
                    .DownloadAndStageAsync(update, progress, CancellationToken.None)
                    .ConfigureAwait(true);
                if (!result.Succeeded || result.Stage == null)
                {
                    FailUpdate(
                        string.IsNullOrWhiteSpace(result.ErrorMessage)
                            ? "The update could not be downloaded. Try again."
                            : result.ErrorMessage,
                        false);
                    return;
                }

                stage = result.Stage;
                _updateProgress = 100;
                _updateProgressIndeterminate = false;
                _updateStatusText = "Installing GameDrop " + update.LatestVersion + " and restarting…";
                RaiseUpdateState();

                if (_hasActiveInstalls != null && _hasActiveInstalls())
                {
                    _updateInstaller.DiscardStage(stage);
                    stage = null;
                    FailUpdate(
                        "Finish or cancel the running game installation before updating GameDrop, then press Update now again.",
                        false);
                    return;
                }

                if (_restartRequested == null)
                {
                    _updateInstaller.DiscardStage(stage);
                    stage = null;
                    FailUpdate(
                        "GameDrop can't restart itself from here. Open the release page to download the update manually.",
                        true);
                    return;
                }

                var launch = _updateInstaller.LaunchApplyHelper(stage, Process.GetCurrentProcess().Id);
                if (!launch.Succeeded)
                {
                    _updateInstaller.DiscardStage(stage);
                    stage = null;
                    FailUpdate(
                        string.IsNullOrWhiteSpace(launch.ErrorMessage)
                            ? "The update helper could not be started. Try again."
                            : launch.ErrorMessage,
                        false);
                    return;
                }

                // The helper waits for this process to exit, then swaps the
                // files and starts GameDrop again. Leave the staging folder in
                // place; it is cleaned up after the next launch.
                stage = null;
                _updateStatusText = "GameDrop is closing to install version " + update.LatestVersion + "…";
                RaiseUpdateState();
                _logger.Info("Updates", "Update " + update.LatestVersion + " handed off to the update helper.");
                _restartRequested();
            }
            catch (Exception exception)
            {
                _logger.Warn("Updates", "The update could not be installed.", exception);
                if (stage != null)
                {
                    _updateInstaller.DiscardStage(stage);
                }

                FailUpdate("The update could not be installed: " + exception.Message, false);
            }
        }

        private void ApplyUpdateProgress(UpdateDownloadProgress progress)
        {
            if (!_updateInProgress || progress == null)
            {
                return;
            }

            var version = _latestUpdate != null ? _latestUpdate.LatestVersion : string.Empty;
            if (progress.Phase == UpdateDownloadPhase.Downloading)
            {
                if (progress.TotalBytes > 0)
                {
                    var percent = (int)Math.Max(0, Math.Min(94, progress.BytesReceived * 94L / progress.TotalBytes));
                    _updateProgress = percent;
                    _updateProgressIndeterminate = false;
                    _updateStatusText = "Downloading GameDrop " + version + "… " + percent + "%";
                }
                else
                {
                    _updateProgress = 0;
                    _updateProgressIndeterminate = true;
                    _updateStatusText = "Downloading GameDrop " + version + "…";
                }
            }
            else if (progress.Phase == UpdateDownloadPhase.Verifying)
            {
                _updateProgress = 95;
                _updateProgressIndeterminate = false;
                _updateStatusText = "Verifying GameDrop " + version + "…";
            }
            else
            {
                _updateProgress = 98;
                _updateProgressIndeterminate = false;
                _updateStatusText = "Unpacking GameDrop " + version + "…";
            }

            RaiseProperties(
                "UpdateProgress",
                "UpdateProgressIndeterminate",
                "UpdateStatusText",
                "UpdateBannerText");
        }

        private void FailUpdate(string message, bool useReleasePage)
        {
            _updateInProgress = false;
            _updateFailed = true;
            _updateMustUseReleasePage = useReleasePage;
            _updateProgress = 0;
            _updateProgressIndeterminate = false;
            _updateStatusText = message;
            _logger.Warn("Updates", message);
            RaiseUpdateState();
            _notifications.Show(message, NotificationKind.Warning);
        }

        private void RaiseUpdateState()
        {
            RaiseProperties(
                "IsCheckingForUpdates",
                "IsUpdating",
                "HasUpdateAvailable",
                "ShowUpdateBanner",
                "UpdateBannerText",
                "UpdateStatusText",
                "UpdateActionText",
                "UpdateReleaseUrl",
                "UpdateProgress",
                "UpdateProgressIndeterminate",
                "CanInstallUpdate",
                "HasUpdateError");
            if (CheckForUpdatesCommand != null)
            {
                CheckForUpdatesCommand.RaiseCanExecuteChanged();
            }

            if (GetUpdateCommand != null)
            {
                GetUpdateCommand.RaiseCanExecuteChanged();
            }

            if (DismissUpdateCommand != null)
            {
                DismissUpdateCommand.RaiseCanExecuteChanged();
            }
        }

        private void OpenUpdateUrl()
        {
            var update = _latestUpdate;
            if (update == null)
            {
                return;
            }

            var url = string.IsNullOrWhiteSpace(update.ReleaseUrl)
                ? _updateService.ReleasesPageUrl
                : update.ReleaseUrl;
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception exception)
            {
                _logger.Warn("Updates", "The update link could not be opened.", exception);
                _notifications.Show(
                    "GameDrop could not open the update link. Visit " + url,
                    NotificationKind.Warning);
            }
        }

        private void DismissUpdateBanner()
        {
            if (_updateBannerDismissed)
            {
                return;
            }

            _updateBannerDismissed = true;
            RaiseUpdateState();
        }

        public string SupportProfile
        {
            get { return "Windows 7 SP1 through Windows 11"; }
        }

        public string RuntimeRequirement
        {
            get { return ".NET Framework 4.8"; }
        }

        public string PrivacyNote
        {
            get
            {
                return "GameDrop keeps its settings, transfer queue and logs on this PC in a local data folder. "
                    + "Torrent data moves directly between you and other peers in the swarm; nothing else is uploaded.";
            }
        }

        public RelayCommand BrowseFolderCommand { get; private set; }
        public RelayCommand UseAutomaticFolderCommand { get; private set; }
        public RelayCommand SelectInstallModeCommand { get; private set; }
        public RelayCommand ClaimMagnetDefaultCommand { get; private set; }
        public RelayCommand SelectCategoryCommand { get; private set; }
        public AsyncRelayCommand ClearLogsCommand { get; private set; }
        public AsyncRelayCommand CheckForUpdatesCommand { get; private set; }
        public AsyncRelayCommand GetUpdateCommand { get; private set; }
        public RelayCommand DismissUpdateCommand { get; private set; }
        public RelayCommand ToggleDesktopShortcutCommand { get; private set; }
        public RelayCommand OpenRepositoryCommand { get; private set; }

        // ===== Local logs =====

        /// <summary>
        /// Optional callback run after logs are deleted so the downloaded
        /// library can forget stale installer and helper log paths.
        /// </summary>
        public Action LogsCleared { get; set; }

        public int LogFileCount
        {
            get { return _logFileCount; }
        }

        public long LogTotalBytes
        {
            get { return _logTotalBytes; }
        }

        public bool HasLogs
        {
            get { return _logFileCount > 0; }
        }

        public bool CanClearLogs
        {
            get { return _logMaintenance != null && _logFileCount > 0; }
        }

        public string LogsSummaryText
        {
            get
            {
                if (_logMaintenance == null)
                {
                    return "Log clearing is not available right now.";
                }

                if (_logFileCount == 0)
                {
                    return "No log files stored on this PC.";
                }

                var files = _logFileCount == 1 ? "1 log file" : _logFileCount + " log files";
                return files + "  ·  " + Formatters.Bytes(_logTotalBytes);
            }
        }

        public string LogsBadgeText
        {
            get
            {
                if (_logMaintenance == null)
                {
                    return "Unavailable";
                }

                if (_logFileCount == 0)
                {
                    return "Empty";
                }

                return _logFileCount + (_logFileCount == 1 ? " file" : " files");
            }
        }

        public string LogsFolderPath
        {
            get { return _logMaintenance == null ? string.Empty : _logMaintenance.LogsDirectory; }
        }

        public string LogClearFeedback
        {
            get { return _logClearFeedback; }
            private set
            {
                if (SetProperty(ref _logClearFeedback, value))
                {
                    OnPropertyChanged("HasLogClearFeedback");
                }
            }
        }

        public bool HasLogClearFeedback
        {
            get { return !string.IsNullOrWhiteSpace(_logClearFeedback); }
        }

        public string ClearLogsButtonText
        {
            get { return "Clear all logs"; }
        }

        public void RefreshLogSummary()
        {
            var count = 0;
            long bytes = 0;
            if (_logMaintenance != null)
            {
                try
                {
                    var summary = _logMaintenance.GetSummary();
                    count = summary.FileCount;
                    bytes = summary.TotalBytes;
                }
                catch (Exception exception)
                {
                    _logger.Warn("Settings", "The log folder could not be read.", exception);
                }
            }

            _logFileCount = count;
            _logTotalBytes = bytes;
            RaiseProperties(
                "LogFileCount",
                "LogTotalBytes",
                "HasLogs",
                "CanClearLogs",
                "LogsSummaryText",
                "LogsBadgeText",
                "LogsFolderPath");
            if (ClearLogsCommand != null)
            {
                ClearLogsCommand.RaiseCanExecuteChanged();
            }
        }

        private async Task ClearLogsAsync()
        {
            var service = _logMaintenance;
            if (service == null)
            {
                _notifications.Show("Log clearing is not available right now.", NotificationKind.Warning);
                return;
            }

            var summary = service.GetSummary();
            if (summary.FileCount == 0)
            {
                RefreshLogSummary();
                LogClearFeedback = "There were no log files to clear.";
                _notifications.Show("There are no GameDrop logs to clear.", NotificationKind.Information);
                return;
            }

            var message = "Delete " + (summary.FileCount == 1 ? "1 log file" : summary.FileCount + " log files")
                + " (" + Formatters.Bytes(summary.TotalBytes) + ") from:\n"
                + service.LogsDirectory + "\n\n"
                + "This removes GameDrop app and installer logs stored on this PC. "
                + "Downloaded files, installed games, settings and transfer progress are not touched.";
            if (!await _dialogs.ConfirmAsync(
                "Clear all GameDrop logs?",
                message,
                "Clear logs",
                "Keep logs"))
            {
                return;
            }

            LogClearResult result;
            try
            {
                result = service.ClearAll();
            }
            catch (Exception exception)
            {
                LogClearFeedback = "The logs could not be cleared: " + exception.Message;
                _notifications.Show(LogClearFeedback, NotificationKind.Error);
                RefreshLogSummary();
                return;
            }

            RefreshLogSummary();
            var after = LogsCleared;
            if (after != null)
            {
                try
                {
                    after();
                }
                catch (Exception exception)
                {
                    _logger.Warn("Settings", "A logs-cleared listener failed.", exception);
                }
            }

            string feedback;
            NotificationKind kind;
            if (result.HasFailures && result.DeletedCount == 0)
            {
                feedback = result.FailedCount == 1
                    ? "No log files could be deleted. 1 file is in use by another process — close it and try again."
                    : "No log files could be deleted. " + result.FailedCount + " files are in use by another process — close them and try again.";
                kind = NotificationKind.Warning;
            }
            else if (result.HasFailures)
            {
                feedback = "Cleared " + (result.DeletedCount == 1 ? "1 log file" : result.DeletedCount + " log files")
                    + " (" + Formatters.Bytes(result.DeletedBytes) + "). "
                    + result.FailedCount
                    + (result.FailedCount == 1 ? " file is in use and could not be deleted." : " files are in use and could not be deleted.");
                kind = NotificationKind.Warning;
            }
            else
            {
                feedback = "Cleared " + (result.DeletedCount == 1 ? "1 log file" : result.DeletedCount + " log files")
                    + " (" + Formatters.Bytes(result.DeletedBytes) + ").";
                kind = NotificationKind.Success;
            }

            LogClearFeedback = feedback;
            _notifications.Show(feedback, kind);
        }

        public void SelectCategory(string category)
        {
            var normalized = NormalizeCategory(category);
            if (normalized == null
                || string.Equals(_selectedCategory, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _selectedCategory = normalized;
            if (string.Equals(normalized, AboutCategory, StringComparison.Ordinal))
            {
                RefreshDesktopShortcutState();
            }

            RaiseProperties(
                "SelectedCategory",
                "IsFolderCategorySelected",
                "IsInstallCategorySelected",
                "IsScheduleCategorySelected",
                "IsMagnetCategorySelected",
                "IsAboutCategorySelected");
        }

        public Task OnActivatedAsync()
        {
            RefreshMagnetHandlerState();
            RefreshFolderState();
            RefreshInstallModeState();
            RefreshScheduleState();
            RefreshLogSummary();
            RefreshDesktopShortcutState();
            return Task.CompletedTask;
        }

        private static string NormalizeCategory(string category)
        {
            switch ((category ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "folder":
                case "download":
                case "downloads":
                    return FolderCategory;
                case "install":
                case "installation":
                    return InstallCategory;
                case "schedule":
                    return ScheduleCategory;
                case "magnet":
                case "magnets":
                    return MagnetCategory;
                case "about":
                case "privacy":
                    return AboutCategory;
                default:
                    return null;
            }
        }

        private static bool IsKnownCategory(string category)
        {
            return NormalizeCategory(category) != null;
        }

        private static string FormatOptionalTime(int? minutes)
        {
            return minutes.HasValue ? DownloadSchedule.FormatMinutes(minutes.Value) : string.Empty;
        }

        private void ApplyStartTimeText()
        {
            if (string.IsNullOrWhiteSpace(_startTimeText))
            {
                StartTimeError = null;
                if (_preferences.DownloadStartMinutes.HasValue)
                {
                    _preferences.DownloadStartMinutes = null;
                }

                RefreshScheduleState();
                return;
            }

            int minutes;
            if (!DownloadSchedule.TryParseTime(_startTimeText, out minutes))
            {
                StartTimeError = "Enter the start time as HH:mm (24-hour), for example 22:00, or leave it blank.";
                return;
            }

            StartTimeError = null;
            if (_preferences.DownloadStartMinutes != minutes)
            {
                _preferences.DownloadStartMinutes = minutes;
            }

            RefreshScheduleState();
        }

        private void ApplyStopTimeText()
        {
            if (string.IsNullOrWhiteSpace(_stopTimeText))
            {
                StopTimeError = null;
                if (_preferences.DownloadStopMinutes.HasValue)
                {
                    _preferences.DownloadStopMinutes = null;
                }

                RefreshScheduleState();
                return;
            }

            int minutes;
            if (!DownloadSchedule.TryParseTime(_stopTimeText, out minutes))
            {
                StopTimeError = "Enter the stop time as HH:mm (24-hour), for example 07:00, or leave it blank.";
                return;
            }

            StopTimeError = null;
            if (_preferences.DownloadStopMinutes != minutes)
            {
                _preferences.DownloadStopMinutes = minutes;
            }

            RefreshScheduleState();
        }

        private void ResetStartTimeText()
        {
            var formatted = FormatOptionalTime(_preferences.DownloadStartMinutes);
            if (!string.Equals(_startTimeText, formatted, StringComparison.Ordinal))
            {
                _startTimeText = formatted;
                OnPropertyChanged("StartTimeText");
            }

            StartTimeError = null;
        }

        private void ResetStopTimeText()
        {
            var formatted = FormatOptionalTime(_preferences.DownloadStopMinutes);
            if (!string.Equals(_stopTimeText, formatted, StringComparison.Ordinal))
            {
                _stopTimeText = formatted;
                OnPropertyChanged("StopTimeText");
            }

            StopTimeError = null;
        }

        private bool StartTextMatchesSaved()
        {
            var saved = _preferences.DownloadStartMinutes;
            if (!saved.HasValue)
            {
                return string.IsNullOrWhiteSpace(_startTimeText);
            }

            int parsed;
            return DownloadSchedule.TryParseTime(_startTimeText, out parsed) && parsed == saved.Value;
        }

        private bool StopTextMatchesSaved()
        {
            var saved = _preferences.DownloadStopMinutes;
            if (!saved.HasValue)
            {
                return string.IsNullOrWhiteSpace(_stopTimeText);
            }

            int parsed;
            return DownloadSchedule.TryParseTime(_stopTimeText, out parsed) && parsed == saved.Value;
        }

        private void RefreshScheduleState()
        {
            if (!HasStartTimeError && !StartTextMatchesSaved())
            {
                var formatted = FormatOptionalTime(_preferences.DownloadStartMinutes);
                if (!string.Equals(_startTimeText, formatted, StringComparison.Ordinal))
                {
                    _startTimeText = formatted;
                    OnPropertyChanged("StartTimeText");
                }
            }

            if (!HasStopTimeError && !StopTextMatchesSaved())
            {
                var formatted = FormatOptionalTime(_preferences.DownloadStopMinutes);
                if (!string.Equals(_stopTimeText, formatted, StringComparison.Ordinal))
                {
                    _stopTimeText = formatted;
                    OnPropertyChanged("StopTimeText");
                }
            }

            RaiseProperties(
                "DownloadScheduleEnabled",
                "IsScheduleEditable",
                "DownloadScheduleSwitchHint",
                "ScheduleBadgeText",
                "DownloadScheduleDescription",
                "ScheduleStatusText");
        }

        private void SelectInstallMode(object parameter)
        {
            var mode = (parameter as string ?? string.Empty).Trim().ToLowerInvariant();
            bool auto;
            if (mode == "on" || mode == "auto")
            {
                auto = true;
            }
            else if (mode == "off" || mode == "manual")
            {
                auto = false;
            }
            else
            {
                return;
            }

            if (_preferences.AutoInstallAfterDownload == auto)
            {
                return;
            }

            _preferences.AutoInstallAfterDownload = auto;
            RefreshInstallModeState();
        }

        private void BrowseFolder()
        {
            string initial = null;
            try
            {
                initial = EffectiveDownloadFolder;
            }
            catch
            {
                // The picker works fine without a starting directory.
            }

            var picked = _dialogs.PickFolder(
                "Choose the default download folder",
                "New magnet downloads will start in this folder. You can still change it for each torrent.",
                initial);
            if (string.IsNullOrWhiteSpace(picked))
            {
                return;
            }

            _preferences.DefaultDownloadFolder = picked;
            RefreshFolderState();
            _notifications.Show("Default download folder updated.", NotificationKind.Success);
        }

        private void UseAutomaticFolder()
        {
            if (!_preferences.HasCustomDownloadFolder)
            {
                return;
            }

            _preferences.DefaultDownloadFolder = null;
            RefreshFolderState();
            _notifications.Show("Download folder set to Automatic.", NotificationKind.Information);
        }

        /// <summary>
        /// Re-claims the magnet choice when the switch is on but Windows
        /// currently resolves magnet: links to another handler.
        /// </summary>
        private void ClaimMagnetDefault()
        {
            if (!_preferences.MagnetHandlerEnabled)
            {
                return;
            }

            if (!MagnetProtocolRegistrar.TryRegister(_logger))
            {
                var reason = MagnetProtocolRegistrar.LastError;
                RefreshMagnetHandlerState();
                _notifications.Show(
                    "GameDrop could not claim magnet links."
                    + (string.IsNullOrWhiteSpace(reason) ? " Check the log for details." : " " + reason),
                    NotificationKind.Error);
                return;
            }

            RefreshMagnetHandlerState();
            if (MagnetProtocolRegistrar.IsDefaultHandler())
            {
                _notifications.Show("Magnet links now open in GameDrop.", NotificationKind.Success);
                return;
            }

            var current = MagnetProtocolRegistrar.GetCurrentHandlerName() ?? "another app";
            _notifications.Show(
                "Windows still opens magnet links with " + current + ". Try again, or check the log for details.",
                NotificationKind.Warning);
        }

        private void RefreshMagnetHandlerState()
        {
            RaiseProperties(
                "MagnetHandlerEnabled",
                "MagnetHandlerBadgeText",
                "MagnetHandlerStatus",
                "ShowMagnetDefaultHint");
            if (ClaimMagnetDefaultCommand != null)
            {
                ClaimMagnetDefaultCommand.RaiseCanExecuteChanged();
            }
        }

        private void RefreshFolderState()
        {
            RaiseProperties(
                "HasCustomDownloadFolder",
                "DownloadFolderModeText",
                "EffectiveDownloadFolder",
                "DownloadFolderHint");
            if (UseAutomaticFolderCommand != null)
            {
                UseAutomaticFolderCommand.RaiseCanExecuteChanged();
            }
        }

        private void RefreshInstallModeState()
        {
            RaiseProperties(
                "IsAutoInstallMode",
                "IsAutoInstallOffMode",
                "InstallModeBadgeText",
                "InstallModeDescription");
        }
    }
}
