using System;
using System.Threading.Tasks;
using GameDrop.App.Infrastructure;
using GameDrop.App.Services;

namespace GameDrop.App.ViewModels
{
    /// <summary>
    /// Composition root for the single-window GameDrop shell. It owns the
    /// portal, add-torrent dialog, settings card and notifications, and
    /// translates magnet links into the review-then-download flow.
    /// </summary>
    public sealed class MainViewModel : ObservableObject
    {
        private readonly DownloadsViewModel _downloads;
        private readonly DownloadPortalViewModel _portal;
        private readonly DownloadedFilesViewModel _downloadedFiles;
        private readonly TorrentAddViewModel _torrentDialog;
        private readonly SettingsViewModel _settings;
        private readonly IDialogService _dialogs;
        private readonly InAppDialogViewModel _dialog;
        private readonly InstallSetupViewModel _installSetup;
        private readonly NotificationService _notifications;
        private readonly UserPreferencesService _preferences;
        private readonly IAppLogger _logger;
        private bool _isTorrentDialogOpen;
        private bool _isSettingsOpen;

        public MainViewModel(
            DownloadsViewModel downloads,
            DownloadPortalViewModel portal,
            DownloadedFilesViewModel downloadedFiles,
            TorrentAddViewModel torrentDialog,
            SettingsViewModel settings,
            IDialogService dialogs,
            NotificationService notifications,
            UserPreferencesService preferences,
            IAppLogger logger)
        {
            _downloads = downloads ?? throw new ArgumentNullException(nameof(downloads));
            _portal = portal ?? throw new ArgumentNullException(nameof(portal));
            _downloadedFiles = downloadedFiles ?? throw new ArgumentNullException(nameof(downloadedFiles));
            _torrentDialog = torrentDialog ?? throw new ArgumentNullException(nameof(torrentDialog));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
            _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
            _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
            _logger = logger ?? NullAppLogger.Instance;
            _dialog = new InAppDialogViewModel();
            _dialog.PropertyChanged += (sender, args) =>
            {
                if (args.PropertyName == "IsOpen")
                {
                    OnPropertyChanged("IsBusy");
                    RaiseCommandStates();
                }
            };

            _installSetup = new InstallSetupViewModel(_dialogs);
            _installSetup.PropertyChanged += (sender, args) =>
            {
                if (args.PropertyName == "IsOpen")
                {
                    OnPropertyChanged("IsInstallSetupOpen");
                    OnPropertyChanged("IsBusy");
                    RaiseCommandStates();
                }
            };
            _torrentDialog.InstallSetupProvider = request => _installSetup.OpenAsync(request);
            _downloadedFiles.InstallSetupProvider = request => _installSetup.OpenAsync(request);
            _downloadedFiles.InstallStartedHandler = item => _portal.ShowDownloadedTab();
            _downloads.DownloadCompleted += OnDownloadCompleted;
            _downloads.Updated += (sender, args) => SyncAutoInstallAuthorizations();

            _torrentDialog.Started += OnTorrentStarted;
            _torrentDialog.CloseRequested += (sender, args) => IsTorrentDialogOpen = false;
            _torrentDialog.PropertyChanged += (sender, args) =>
            {
                if (args.PropertyName == "IsStarting" || args.PropertyName == "CanClose")
                {
                    RaiseCommandStates();
                }
            };
            _portal.PropertyChanged += (sender, args) =>
            {
                if (args.PropertyName == "ActiveSummary")
                {
                    OnPropertyChanged("ActiveSummary");
                }
                else if (args.PropertyName == "GlobalRateText")
                {
                    OnPropertyChanged("GlobalRateText");
                }
                else if (args.PropertyName == "TransferCountText")
                {
                    OnPropertyChanged("TransferCountText");
                }
            };

            _portal.SelectedDownload = null;
            _downloads.EntryActivated += (sender, args) =>
            {
                if (args != null && args.Entry != null)
                {
                    _portal.Open(args.Entry);
                }
            };
            _portal.Open(null);

            AddMagnetCommand = new AsyncRelayCommand(
                AddMagnetAsync,
                () => !IsTorrentDialogOpen && !_dialog.IsOpen && !_installSetup.IsOpen,
                exception => ReportError("open the magnet dialog", exception));
            OpenSettingsCommand = new AsyncRelayCommand(
                OpenSettingsAsync,
                () => !IsSettingsOpen && !IsTorrentDialogOpen && !_dialog.IsOpen && !_installSetup.IsOpen);
            CloseSettingsCommand = new RelayCommand(_ => CloseSettings(), _ => IsSettingsOpen);
            CloseTorrentDialogCommand = new RelayCommand(
                _ => CloseTorrentDialog(),
                _ => IsTorrentDialogOpen && !_installSetup.IsOpen);
            DismissNotificationCommand = new RelayCommand(_ => Notifications.Hide());
        }

        /// <summary>
        /// Set by the window layer. Shows the manual magnet-input dialog and
        /// returns a validated magnet URI, or null when the user cancels.
        /// </summary>
        public Func<string> MagnetInputProvider { get; set; }

        public DownloadsViewModel Downloads { get { return _downloads; } }
        public DownloadPortalViewModel Portal { get { return _portal; } }
        public DownloadedFilesViewModel DownloadedFiles { get { return _downloadedFiles; } }
        public TorrentAddViewModel TorrentDialog { get { return _torrentDialog; } }
        public SettingsViewModel Settings { get { return _settings; } }
        public InAppDialogViewModel Dialog { get { return _dialog; } }
        public InstallSetupViewModel InstallSetup { get { return _installSetup; } }
        public NotificationService Notifications { get { return _notifications; } }

        public string ActiveSummary
        {
            get { return _portal.ActiveSummary; }
        }

        public string GlobalRateText
        {
            get { return _portal.GlobalRateText; }
        }

        public string TransferCountText
        {
            get { return _portal.TransferCountText; }
        }

        public string AppVersion
        {
            get { return typeof(MainViewModel).Assembly.GetName().Version.ToString(3); }
        }

        public bool IsTorrentDialogOpen
        {
            get { return _isTorrentDialogOpen; }
            private set
            {
                if (SetProperty(ref _isTorrentDialogOpen, value))
                {
                    OnPropertyChanged("IsBusy");
                    RaiseCommandStates();
                }
            }
        }

        public bool IsSettingsOpen
        {
            get { return _isSettingsOpen; }
            private set
            {
                if (SetProperty(ref _isSettingsOpen, value))
                {
                    OnPropertyChanged("IsBusy");
                    RaiseCommandStates();
                }
            }
        }

        public bool IsInstallSetupOpen
        {
            get { return _installSetup != null && _installSetup.IsOpen; }
        }

        public bool IsBusy
        {
            get
            {
                return IsTorrentDialogOpen
                    || IsSettingsOpen
                    || IsInstallSetupOpen
                    || (_dialog != null && _dialog.IsOpen);
            }
        }

        public AsyncRelayCommand AddMagnetCommand { get; private set; }
        public AsyncRelayCommand OpenSettingsCommand { get; private set; }
        public RelayCommand CloseSettingsCommand { get; private set; }
        public RelayCommand CloseTorrentDialogCommand { get; private set; }
        public RelayCommand DismissNotificationCommand { get; private set; }

        /// <summary>
        /// Shows the add-download dialog for a magnet URI or a direct HTTP(S)
        /// link. Used by the magnet: protocol handler, the single-instance
        /// forwarder and the manual "Add magnet or direct link" entry point.
        /// Safe to call before the window is visible.
        /// </summary>
        public async Task ShowMagnetAsync(string magnetUri)
        {
            if (string.IsNullOrWhiteSpace(magnetUri))
            {
                return;
            }

            // An incoming magnet replaces any open confirmation or setup card
            // so the add dialog is never trapped under a stale prompt.
            if (_installSetup.IsOpen)
            {
                _installSetup.CancelFromWindow();
            }

            _dialog.Cancel();

            if (IsSettingsOpen)
            {
                CloseSettings();
            }

            IsTorrentDialogOpen = true;
            await _torrentDialog.LoadAsync(magnetUri);
        }

        private async Task AddMagnetAsync()
        {
            var provider = MagnetInputProvider;
            if (provider == null || IsTorrentDialogOpen || _dialog.IsOpen || _installSetup.IsOpen)
            {
                return;
            }

            string magnet;
            try
            {
                magnet = provider();
            }
            catch (Exception exception)
            {
                ReportError("open the magnet dialog", exception);
                return;
            }

            if (string.IsNullOrWhiteSpace(magnet))
            {
                return;
            }

            await ShowMagnetAsync(magnet);
        }

        private async Task OpenSettingsAsync()
        {
            if (IsSettingsOpen || IsTorrentDialogOpen || _dialog.IsOpen || _installSetup.IsOpen)
            {
                return;
            }

            await _settings.OnActivatedAsync();
            IsSettingsOpen = true;
        }

        private void CloseSettings()
        {
            IsSettingsOpen = false;
        }

        private void CloseTorrentDialog()
        {
            if (_torrentDialog.CanClose && !_installSetup.IsOpen)
            {
                _torrentDialog.RequestClose();
            }
        }

        private void OnDownloadCompleted(object sender, DownloadEntryEventArgs args)
        {
            if (args == null || args.Entry == null)
            {
                return;
            }

            try
            {
                _downloadedFiles.RegisterCompletedDownload(args.Entry);
            }
            catch (Exception exception)
            {
                _logger.Error("Downloaded", "A completed download could not be added to Downloaded files.", exception);
            }
        }

        /// <summary>
        /// Keeps the pre-authorized waiting install helpers in step with the
        /// transfer queue: one is launched when a download with Auto
        /// installation ON starts, and cancelled when that transfer fails or
        /// is removed.
        /// </summary>
        private void SyncAutoInstallAuthorizations()
        {
            try
            {
                _downloadedFiles.SyncAutoInstallAuthorizations(_downloads.Entries);
            }
            catch (Exception exception)
            {
                _logger.Warn("Downloaded", "Auto install authorization could not be synchronized.", exception);
            }
        }

        private void OnTorrentStarted(object sender, TorrentStartedEventArgs args)
        {
            if (args == null || args.Download == null)
            {
                return;
            }

            IsTorrentDialogOpen = false;
            DownloadEntryViewModel entry = null;
            try
            {
                entry = _downloads.Track(args.Download, args.InstallOptions);
            }
            catch (Exception exception)
            {
                _logger.Error("Downloads", "The new download could not be added to the queue view.", exception);
            }

            if (entry != null)
            {
                _portal.Open(entry);
                if (entry.IsScheduled)
                {
                    _notifications.Show(
                        "Download scheduled: " + entry.Title,
                        NotificationKind.Information);
                }
                else
                {
                    _notifications.Show("Download started: " + entry.Title, NotificationKind.Success);
                }
            }
        }

        private void RaiseCommandStates()
        {
            if (AddMagnetCommand != null)
            {
                AddMagnetCommand.RaiseCanExecuteChanged();
            }

            if (OpenSettingsCommand != null)
            {
                OpenSettingsCommand.RaiseCanExecuteChanged();
            }

            if (CloseSettingsCommand != null)
            {
                CloseSettingsCommand.RaiseCanExecuteChanged();
            }

            if (CloseTorrentDialogCommand != null)
            {
                CloseTorrentDialogCommand.RaiseCanExecuteChanged();
            }
        }

        private void ReportError(string action, Exception exception)
        {
            _logger.Error("App", "Could not " + action + ".", exception);
            _notifications.Show("GameDrop could not " + action + ". " + exception.Message, NotificationKind.Error);
        }
    }
}
