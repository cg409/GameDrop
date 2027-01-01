using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using GameDrop.App.Infrastructure;
using GameDrop.App.Services;
using GameDrop.App.ViewModels;
using GameDrop.App.Views;

namespace GameDrop.App
{
    public partial class App : Application
    {
        private FileAppLogger _logger;
        private MainViewModel _main;
        private BitTorrentDownloadService _downloadEngine;
        private DirectDownloadService _directDownloads;
        private AutoInstallService _autoInstall;
        private SingleInstanceCoordinator _singleInstance;
        private UserPreferencesService _preferences;
        private string _pendingMagnetUri;
        private bool _firstRunDefaultsApplied;
        private bool _desktopShortcutCreated;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // The update helper is a short-lived copy of this same executable
            // staged outside the install folder. It waits for the running app
            // to exit, swaps files and relaunches GameDrop. Like the install
            // helper it must run before logging, single-instance handling and
            // window creation, then exit with its own code.
            if (UpdateApplyHost.IsApplyInvocation(e.Args))
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var planPath = UpdateApplyHost.FindPlanPath(e.Args);
                Shutdown(UpdateApplyHost.Run(planPath));
                return;
            }

            // The elevated install helper is a short-lived second mode of this
            // same executable. It must run before single-instance handling and
            // window creation, then exit with its own code.
            if (InstallHelperHost.IsHelperInvocation(e.Args))
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var requestPath = InstallHelperHost.FindRequestPath(e.Args);
                Shutdown(InstallHelperHost.Run(requestPath));
                return;
            }

            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

            AppPaths paths;
            try
            {
                paths = new AppPaths();
                paths.EnsureCreated();
                _logger = new FileAppLogger(paths.LogsDirectory);
            }
            catch (Exception exception)
            {
                // No main window exists yet, so the styled standalone prompt
                // carries the message. Explicit shutdown keeps the exit code.
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                MessageDialogWindow.Show(
                    "GameDrop could not start",
                    "GameDrop could not create its local data folder.\n\n"
                    + exception.Message
                    + "\n\nSet the GAMEDROP_DATA_DIR environment variable to a writable folder and try again.",
                    MessageDialogKind.Error);
                Shutdown(1);
                return;
            }

            _logger.Info("App", "GameDrop " + typeof(App).Assembly.GetName().Version
                + " starting on " + Environment.OSVersion + ".");
            _logger.Info("App", "Data directory: " + paths.RootDirectory);

            AcquireSingleInstance(e.Args);
            if (!_singleInstance.IsPrimary)
            {
                ForwardToPrimaryInstance(e.Args);
                _singleInstance.Dispose();
                _singleInstance = null;
                Shutdown(0);
                return;
            }

            try
            {
                var dialogs = new DialogService();
                var notifications = new NotificationService();
                var isFreshInstall = !File.Exists(paths.SettingsPath);
                var preferences = new UserPreferencesService(
                    new AppSettingsService(paths.SettingsPath, _logger),
                    _logger);
                if (isFreshInstall)
                {
                    // A fresh install starts with Auto installation and magnet
                    // handling already enabled and puts a GameDrop shortcut on
                    // the desktop; a one-time notice explains it.
                    _firstRunDefaultsApplied = preferences.ApplyFirstRunDefaults();
                    _desktopShortcutCreated = DesktopShortcutService.EnsureCreated(_logger);
                }

                _preferences = preferences;

                // Keep the per-user registration and default magnet choice in
                // sync with the saved preference. Registering is idempotent and
                // leaves an already valid association untouched, so a launch
                // does not rewrite hashes or timestamps. When the preference is
                // off, only leftover GameDrop keys are cleaned up; another
                // app's magnet choice is never changed.
                if (preferences.MagnetHandlerEnabled)
                {
                    if (!MagnetProtocolRegistrar.TryRegister(_logger))
                    {
                        _logger.Warn(
                            "App",
                            "The saved magnet handler could not be applied: "
                            + (MagnetProtocolRegistrar.LastError ?? "unknown reason"));
                    }
                }
                else
                {
                    MagnetProtocolRegistrar.ReconcileDisabled(_logger);
                }

                _downloadEngine = new BitTorrentDownloadService(
                    paths.TorrentCacheDirectory,
                    _logger);
                _directDownloads = new DirectDownloadService(_logger);
                var downloadSessions = new DownloadSessionStore(paths.DownloadsPath, _logger);
                var speedBaseline = new SpeedBaselineStore(paths.SpeedBaselinePath, _logger);
                speedBaseline.Load();
                var downloads = new DownloadsViewModel(
                    _downloadEngine,
                    notifications,
                    preferences,
                    downloadSessions,
                    dialogs,
                    _logger,
                    _directDownloads,
                    null,
                    speedBaseline);
                var downloadedStore = new DownloadedLibraryStore(paths.DownloadedFilesPath, _logger);
                _autoInstall = new AutoInstallService(
                    paths.InstallsDirectory,
                    paths.LogsDirectory,
                    _logger,
                    paths.EngineCacheDirectory);
                var downloadedFiles = new DownloadedFilesViewModel(
                    downloadedStore,
                    _autoInstall,
                    preferences,
                    dialogs,
                    notifications,
                    _logger);
                downloadedFiles.Load();
                var portal = new DownloadPortalViewModel(
                    downloads,
                    downloadedFiles,
                    dialogs,
                    notifications,
                    _logger);
                var torrentDialog = new TorrentAddViewModel(
                    _downloadEngine,
                    dialogs,
                    notifications,
                    _logger,
                    preferences,
                    _directDownloads);
                var logMaintenance = new LogMaintenanceService(paths.LogsDirectory, _logger);
                var updateService = new UpdateService(_logger);
                var updateInstaller = new UpdateInstallerService(
                    _logger,
                    paths.UpdatesDirectory,
                    UpdateInstallerService.ResolveInstallDirectory(),
                    paths.LogsDirectory);
                updateInstaller.CleanupStaleWork();
                var settings = new SettingsViewModel(
                    preferences,
                    dialogs,
                    notifications,
                    _logger,
                    null,
                    logMaintenance,
                    updateService,
                    updateInstaller,
                    () => downloadedFiles.HasActiveInstalls,
                    CloseForUpdate);
                settings.LogsCleared = () => downloadedFiles.RefreshLogAvailability();

                _main = new MainViewModel(
                    downloads,
                    portal,
                    downloadedFiles,
                    torrentDialog,
                    settings,
                    dialogs,
                    notifications,
                    preferences,
                    _logger);

                // Confirmation prompts are rendered inside the main window by
                // the shared dialog card, never by native Windows message boxes.
                dialogs.AttachConfirmHandler(
                    (title, message, confirmText, cancelText) =>
                        _main.Dialog.ConfirmAsync(title, message, confirmText, cancelText));

                _pendingMagnetUri = FindMagnetUri(e.Args);
                if (_pendingMagnetUri != null)
                {
                    _logger.Info("Downloads", "A link was passed on the command line.");
                }

                _singleInstance.StartListening(OnForwardedMessage);

                var window = new MainWindow
                {
                    DataContext = _main
                };
                _main.MagnetInputProvider = () => MagnetInputWindow.Prompt(window);

                MainWindow = window;
                window.Loaded += OnMainWindowLoaded;
                window.Show();
            }
            catch (Exception exception)
            {
                _logger.Error("App", "The application shell could not be created.", exception);
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                MessageDialogWindow.Show(
                    "GameDrop could not start",
                    "GameDrop could not create its main window.\n\n" + exception.Message,
                    MessageDialogKind.Error);
                Shutdown(1);
            }
        }

        private void AcquireSingleInstance(string[] arguments)
        {
            _singleInstance = SingleInstanceCoordinator.Acquire(_logger);
            if (_singleInstance.IsPrimary)
            {
                return;
            }

            _logger.Info("App", "Another GameDrop instance is already running; forwarding this launch.");
        }

        private void ForwardToPrimaryInstance(string[] arguments)
        {
            var magnet = FindMagnetUri(arguments);
            var message = magnet ?? "activate";
            if (_singleInstance.TrySend(message, TimeSpan.FromSeconds(5)))
            {
                return;
            }

            _logger.Warn(
                "App",
                "The running GameDrop instance could not be reached, so this launch was ignored.");
            MessageDialogWindow.Show(
                "GameDrop",
                "GameDrop is already running but did not respond.\n\n"
                + "Close the other window and try the link again.",
                MessageDialogKind.Information);
        }

        private async void OnMainWindowLoaded(object sender, RoutedEventArgs e)
        {
            try
            {
                await _main.Downloads.RestoreAsync();
            }
            catch (Exception exception)
            {
                _logger.Error("App", "Saved downloads could not be restored.", exception);
            }

            try
            {
                _main.DownloadedFiles.ResumePendingJobs();
            }
            catch (Exception exception)
            {
                _logger.Error("App", "Pending install jobs could not be resumed.", exception);
            }

            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (_firstRunDefaultsApplied)
            {
                await ShowFirstRunDefaultsNoticeAsync();
            }
            else
            {
                await ShowFirstOpenNoticeIfNeededAsync();
                ShowMagnetSetupIfNeeded();
            }

            if (_pendingMagnetUri != null)
            {
                var magnet = _pendingMagnetUri;
                _pendingMagnetUri = null;
                await _main.ShowMagnetAsync(magnet);
            }

            // Show the outcome of an update the helper installed before this
            // launch (for example a success toast after GameDrop restarted).
            try
            {
                _main.Settings.HandlePreviousUpdateResult();
            }
            catch (Exception exception)
            {
                _logger.Warn("Updates", "The previous update result could not be shown.", exception);
            }

            // Serverless update check: reads the latest GitHub release once in
            // the background and quietly shows a banner if a newer version exists.
            try
            {
                await _main.Settings.CheckForUpdatesAsync(true);
            }
            catch (Exception exception)
            {
                _logger.Warn("Updates", "The startup update check failed.", exception);
            }
        }

        /// <summary>
        /// Closes the main window without the active-install prompt after the
        /// update helper has been started. The helper waits for this process
        /// to exit, replaces the app files and launches GameDrop again.
        /// </summary>
        private void CloseForUpdate()
        {
            var window = MainWindow as GameDrop.App.MainWindow;
            if (window == null)
            {
                return;
            }

            window.AllowCloseWithoutPrompt();
            window.Close();
        }

        /// <summary>
        /// Tells the user on a fresh install that Auto installation and magnet
        /// handling are already on, where to change them and (when one was
        /// created) that a desktop shortcut is waiting on the desktop. Shown
        /// once, inside the main window, after which the notice flag is saved.
        /// </summary>
        private async Task ShowFirstRunDefaultsNoticeAsync()
        {
            if (_preferences == null
                || _main == null
                || _preferences.FirstRunDefaultsNoticeShown)
            {
                return;
            }

            try
            {
                var message = "Auto installation is on: finished downloads install right away with the options you chose before the download.\n\n"
                    + "GameDrop also handles magnet links, so links you click open straight in GameDrop for review before anything downloads.\n\n"
                    + "Both are already on. You can change them any time in Settings (Ctrl+,).";
                if (_desktopShortcutCreated)
                {
                    message += "\n\nA GameDrop shortcut was added to your desktop.";
                }

                await _main.Dialog.ShowMessageAsync(
                    "GameDrop is ready to go",
                    message,
                    "Got it",
                    "FIRST RUN");
            }
            catch (Exception exception)
            {
                _logger?.Warn("App", "The first-run notice could not be shown.", exception);
            }
            finally
            {
                _preferences.MarkFirstRunDefaultsNoticeShown();
            }
        }

        /// <summary>
        /// Shows a one-time welcome note on the very first launch, inside the
        /// main window so it uses the same GameDrop dialog card rather than a
        /// native Windows message box. The flag is saved as soon as the note
        /// is dismissed, so it never repeats.
        /// </summary>
        private async Task ShowFirstOpenNoticeIfNeededAsync()
        {
            if (_preferences == null
                || _preferences.FirstOpenNoticeShown
                || _main == null)
            {
                return;
            }

            try
            {
                await _main.Dialog.ShowMessageAsync(
                    "Welcome to GameDrop",
                    "Add a magnet or direct download link, review the files, then press Start download.\n\n"
                    + "Closing GameDrop never crashes or corrupts a download. Files already downloaded stay on this PC, and unfinished downloads continue where they left off — even if you come back another day.\n\n"
                    + "Open Settings (Ctrl+,) to choose the download folder, set an optional start and stop window, change Auto installation, or decide how magnet links open.",
                    "Got it",
                    "WELCOME");
            }
            finally
            {
                _preferences.MarkFirstOpenNoticeShown();
            }
        }

        /// <summary>
        /// Asks once, on the first launch, whether GameDrop should handle
        /// magnet links. The answer is persisted either way, and the same
        /// setting stays available in Settings.
        /// </summary>
        private void ShowMagnetSetupIfNeeded()
        {
            if (_preferences == null
                || _preferences.MagnetHandlerPrompted
                || MainWindow == null)
            {
                return;
            }

            var dialog = new MagnetSetupWindow
            {
                Owner = MainWindow
            };
            var enable = dialog.ShowDialog() == true;

            if (!enable)
            {
                var unregistered = MagnetProtocolRegistrar.Unregister(_logger);
                _preferences.SaveMagnetChoice(false);
                if (!unregistered)
                {
                    _logger.Warn(
                        "App",
                        "Leftover magnet registration could not be removed during first-run setup: "
                        + (MagnetProtocolRegistrar.LastError ?? "unknown reason"));
                }

                _logger.Info("App", "The magnet handler was declined during first-run setup.");
                return;
            }

            var registered = MagnetProtocolRegistrar.TryRegister(_logger);
            _preferences.SaveMagnetChoice(registered);

            if (!registered)
            {
                var reason = MagnetProtocolRegistrar.LastError;
                _main.Notifications.Show(
                    "GameDrop could not take over magnet links."
                    + (string.IsNullOrWhiteSpace(reason) ? " You can retry in Settings." : " " + reason),
                    NotificationKind.Error);
                return;
            }

            if (MagnetProtocolRegistrar.IsDefaultHandler())
            {
                _main.Notifications.Show(
                    "Magnet links now open in GameDrop.",
                    NotificationKind.Success);
                return;
            }

            var current = MagnetProtocolRegistrar.GetCurrentHandlerName() ?? "another app";
            _main.Notifications.Show(
                "GameDrop is on, but Windows still opens magnet links with "
                + current + ". Open Settings › Magnet links and choose Use GameDrop to switch.",
                NotificationKind.Information);
        }

        private void OnForwardedMessage(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() => HandleForwardedMessageAsync(message)));
        }

        private async void HandleForwardedMessageAsync(string message)
        {
            try
            {
                BringToFront();
                var magnet = NormalizeMagnet(message);
                if (magnet != null && _main != null)
                {
                    await _main.ShowMagnetAsync(magnet);
                }
            }
            catch (Exception exception)
            {
                _logger?.Error("App", "A forwarded link could not be handled.", exception);
            }
        }

        private void BringToFront()
        {
            try
            {
                var window = MainWindow;
                if (window == null)
                {
                    return;
                }

                if (window.WindowState == WindowState.Minimized)
                {
                    window.WindowState = WindowState.Normal;
                }

                window.Show();
                window.Activate();
            }
            catch (Exception exception)
            {
                _logger?.Warn("App", "The running window could not be activated.", exception);
            }
        }

        private static string FindMagnetUri(string[] arguments)
        {
            if (arguments == null)
            {
                return null;
            }

            foreach (var argument in arguments)
            {
                var magnet = NormalizeMagnet(argument);
                if (magnet != null)
                {
                    return magnet;
                }
            }

            return null;
        }

        private static string NormalizeMagnet(string value)
        {
            string normalized;
            bool isDirect;
            if (!DownloadLinkHelper.TryNormalize(value, out normalized, out isDirect))
            {
                return null;
            }

            return normalized;
        }

        /// <summary>
        /// Windows is shutting down or the user is logging off. Let the window
        /// close without the active-install warning so the session is never
        /// blocked by a confirmation card.
        /// </summary>
        protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
        {
            var window = MainWindow as MainWindow;
            if (window != null)
            {
                window.AllowCloseWithoutPrompt();
            }

            base.OnSessionEnding(e);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (_logger != null)
            {
                _logger.Info("App", "GameDrop exiting with code " + e.ApplicationExitCode + ".");
            }

            if (_singleInstance != null)
            {
                _singleInstance.Dispose();
                _singleInstance = null;
            }

            if (_main != null)
            {
                try
                {
                    // Stop restoring before the engine goes away, then persist
                    // the queue. The torrent files and fast-resume data remain
                    // on disk either way.
                    _main.Downloads.Shutdown();
                    _main.Downloads.SaveSession();
                }
                catch (Exception exception)
                {
                    _logger.Warn("App", "The download queue could not be saved on exit.", exception);
                }

                try
                {
                    _main.DownloadedFiles.Shutdown();
                }
                catch (Exception exception)
                {
                    _logger.Warn("App", "The downloaded files list could not be saved on exit.", exception);
                }
            }

            if (_directDownloads != null)
            {
                _directDownloads.Dispose();
                _directDownloads = null;
            }

            if (_autoInstall != null)
            {
                _autoInstall.Dispose();
                _autoInstall = null;
            }

            if (_downloadEngine != null)
            {
                _downloadEngine.Dispose();
                _downloadEngine = null;
            }

            base.OnExit(e);
        }

        private void OnDispatcherUnhandledException(
            object sender,
            DispatcherUnhandledExceptionEventArgs e)
        {
            try
            {
                if (_logger != null)
                {
                    _logger.Error("App", "Unhandled user-interface exception.", e.Exception);
                }

                MessageDialogWindow.Show(
                    "GameDrop problem",
                    "GameDrop hit an unexpected problem.\n\n"
                    + e.Exception.Message
                    + "\n\nTechnical details were written to the GameDrop log. You can continue, but the current window may be unstable.",
                    MessageDialogKind.Warning,
                    MainWindow as Window);
                e.Handled = true;
            }
            catch
            {
                // Never let the exception handler itself crash the process.
            }
        }

        private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            try
            {
                _logger?.Error(
                    "App",
                    "Unhandled application exception. Terminating: " + e.IsTerminating,
                    e.ExceptionObject as Exception);
            }
            catch
            {
                // Best effort only.
            }
        }

        private void OnUnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
        {
            try
            {
                _logger?.Warn("App", "An unobserved task exception was reported.", e.Exception);
                e.SetObserved();
            }
            catch
            {
                // Best effort only.
            }
        }
    }
}
