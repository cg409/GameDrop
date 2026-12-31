using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using GameDrop.App.Infrastructure;
using GameDrop.App.Services;

namespace GameDrop.App.ViewModels
{
    /// <summary>
    /// Drives the transfer list and detail body. Shares row view models with
    /// the rest of the app, so pause/resume and removal behave identically
    /// everywhere and there is only one live representation per torrent.
    /// </summary>
    public sealed class DownloadPortalViewModel : ObservableObject
    {
        private readonly DownloadsViewModel _downloads;
        private readonly IDialogService _dialogs;
        private readonly NotificationService _notifications;
        private readonly IAppLogger _logger;
        private readonly RelayCommand _selectCommand;
        private DownloadEntryViewModel _selectedDownload;
        private string _activeTab = "transfers";
        private string _globalRateText = "↓ 0 B/s    ↑ 0 B/s";
        private string _activeSummary = "No transfers";
        private string _transferCountText = "0 transfers";

        public DownloadPortalViewModel(
            DownloadsViewModel downloads,
            DownloadedFilesViewModel downloadedFiles,
            IDialogService dialogs,
            NotificationService notifications,
            IAppLogger logger)
        {
            _downloads = downloads ?? throw new ArgumentNullException(nameof(downloads));
            DownloadedFiles = downloadedFiles ?? throw new ArgumentNullException(nameof(downloadedFiles));
            _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
            _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
            _logger = logger ?? NullAppLogger.Instance;

            Downloads = downloads.Entries;
            Downloads.CollectionChanged += OnDownloadsChanged;
            _downloads.Updated += (sender, args) => RefreshGlobalState();

            _selectCommand = new RelayCommand(parameter =>
            {
                var entry = parameter as DownloadEntryViewModel;
                if (entry != null)
                {
                    SelectedDownload = entry;
                }
            });
            PauseResumeCommand = new AsyncRelayCommand(
                ToggleAsync,
                () => SelectedDownload != null && SelectedDownload.CanPauseResume,
                exception => ReportError("pause or resume that download", exception));
            RemoveCommand = new AsyncRelayCommand(
                RemoveAsync,
                () => SelectedDownload != null,
                exception => ReportError("remove that download", exception));
            OpenFolderCommand = new RelayCommand(_ => OpenFolder());
            CopyMagnetCommand = new RelayCommand(_ => CopyMagnet());
            SelectTabCommand = new RelayCommand(SelectTab);
        }

        public ObservableCollection<DownloadEntryViewModel> Downloads { get; private set; }
        public DownloadedFilesViewModel DownloadedFiles { get; private set; }

        public RelayCommand SelectCommand
        {
            get { return _selectCommand; }
        }

        public RelayCommand SelectTabCommand { get; private set; }

        public bool IsTransfersTab
        {
            get { return string.Equals(_activeTab, "transfers", StringComparison.OrdinalIgnoreCase); }
            set
            {
                if (value)
                {
                    SelectTab("transfers");
                }
            }
        }

        public bool IsDownloadedTab
        {
            get { return string.Equals(_activeTab, "downloaded", StringComparison.OrdinalIgnoreCase); }
            set
            {
                if (value)
                {
                    SelectTab("downloaded");
                }
            }
        }

        public AsyncRelayCommand PauseResumeCommand { get; private set; }
        public AsyncRelayCommand RemoveCommand { get; private set; }
        public RelayCommand OpenFolderCommand { get; private set; }
        public RelayCommand CopyMagnetCommand { get; private set; }

        public DownloadEntryViewModel SelectedDownload
        {
            get { return _selectedDownload; }
            set
            {
                var requested = value;
                if (requested != null && !Downloads.Contains(requested))
                {
                    requested = null;
                }

                if (requested == null && Downloads.Count > 0)
                {
                    // A ListBox briefly pushes null while its selected row is
                    // being removed. Repair to a real row and notify again so
                    // the control re-syncs instead of stranding selection.
                    requested = _selectedDownload != null && Downloads.Contains(_selectedDownload)
                        ? _selectedDownload
                        : SelectPreferredDownload();
                }

                if (ReferenceEquals(_selectedDownload, requested))
                {
                    if (!ReferenceEquals(value, requested))
                    {
                        OnPropertyChanged();
                    }

                    return;
                }

                if (_selectedDownload != null)
                {
                    _selectedDownload.PropertyChanged -= OnSelectedDownloadChanged;
                }

                _selectedDownload = requested;
                if (_selectedDownload != null)
                {
                    _selectedDownload.PropertyChanged += OnSelectedDownloadChanged;
                }

                OnPropertyChanged();
                OnPropertyChanged("HasSelection");
                OnPropertyChanged("SelectedFolderText");
                OnPropertyChanged("CopyLinkText");
                OnPropertyChanged("CopyLinkToolTip");
                OnPropertyChanged("CopyLinkAutomationName");
                PauseResumeCommand.RaiseCanExecuteChanged();
                RemoveCommand.RaiseCanExecuteChanged();
            }
        }

        public bool HasSelection
        {
            get { return _selectedDownload != null; }
        }

        public bool HasDownloads
        {
            get { return Downloads.Count > 0; }
        }

        public bool ShowEmpty
        {
            get { return Downloads.Count == 0; }
        }

        public string SelectedFolderText
        {
            get { return _selectedDownload == null ? string.Empty : _selectedDownload.SavePath; }
        }

        public string GlobalRateText
        {
            get { return _globalRateText; }
            private set { SetProperty(ref _globalRateText, value); }
        }

        public string ActiveSummary
        {
            get { return _activeSummary; }
            private set { SetProperty(ref _activeSummary, value); }
        }

        public string TransferCountText
        {
            get { return _transferCountText; }
            private set { SetProperty(ref _transferCountText, value); }
        }

        public string PauseResumeText
        {
            get
            {
                if (_selectedDownload != null && _selectedDownload.IsResumable)
                {
                    return "Resume";
                }

                return "Pause";
            }
        }

        /// <summary>
        /// Label for the copy button: direct downloads copy their URL instead
        /// of a magnet link.
        /// </summary>
        public string CopyLinkText
        {
            get { return IsDirectSelection ? "Copy link" : "Copy magnet"; }
        }

        public string CopyLinkToolTip
        {
            get
            {
                return IsDirectSelection
                    ? "Copy the original download link"
                    : "Copy the original magnet link";
            }
        }

        public string CopyLinkAutomationName
        {
            get { return IsDirectSelection ? "Copy download link" : "Copy magnet link"; }
        }

        private bool IsDirectSelection
        {
            get { return _selectedDownload != null && _selectedDownload.IsDirect; }
        }

        public void Open(DownloadEntryViewModel entry)
        {
            if (entry == null)
            {
                entry = SelectPreferredDownload();
            }

            SelectedDownload = entry;
            SelectTab("transfers");
            RefreshGlobalState();
        }

        private void SelectTab(object parameter)
        {
            var tab = (parameter as string ?? string.Empty).Trim().ToLowerInvariant();
            if (tab != "transfers" && tab != "downloaded")
            {
                return;
            }

            if (string.Equals(_activeTab, tab, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _activeTab = tab;
            OnPropertyChanged("IsTransfersTab");
            OnPropertyChanged("IsDownloadedTab");
        }

        public void ShowDownloadedTab()
        {
            SelectTab("downloaded");
        }

        public void RefreshGlobalState()
        {
            var downloadRate = 0L;
            var uploadRate = 0L;
            var downloading = 0;
            var scheduled = 0;
            var paused = 0;
            var completed = 0;
            var failed = 0;

            foreach (var entry in Downloads)
            {
                downloadRate += entry.DownloadRate;
                uploadRate += entry.UploadRate;
                switch (entry.State)
                {
                    case TorrentTransferState.Starting:
                    case TorrentTransferState.Downloading:
                    case TorrentTransferState.Verifying:
                        downloading++;
                        break;
                    case TorrentTransferState.Scheduled:
                        scheduled++;
                        break;
                    case TorrentTransferState.Paused:
                        paused++;
                        break;
                    case TorrentTransferState.Completed:
                        completed++;
                        break;
                    case TorrentTransferState.Failed:
                        failed++;
                        break;
                }
            }

            GlobalRateText = "↓ " + TorrentFormatting.Rate(downloadRate)
                + "    ↑ " + TorrentFormatting.Rate(uploadRate);

            if (DownloadingCount(downloading, scheduled, paused, completed, failed) == 0)
            {
                ActiveSummary = "No transfers";
                return;
            }

            var parts = new System.Collections.Generic.List<string>(5);
            if (downloading > 0)
            {
                parts.Add(downloading + " active");
            }

            if (scheduled > 0)
            {
                parts.Add(scheduled + " scheduled");
            }

            if (paused > 0)
            {
                parts.Add(paused + " paused");
            }

            if (completed > 0)
            {
                parts.Add(completed + " completed");
            }

            if (failed > 0)
            {
                parts.Add(failed + " failed");
            }

            ActiveSummary = string.Join("  ·  ", parts);
            OnPropertyChanged("PauseResumeText");
        }

        private static int DownloadingCount(int downloading, int scheduled, int paused, int completed, int failed)
        {
            return downloading + scheduled + paused + completed + failed;
        }

        private void OnDownloadsChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            TransferCountText = Downloads.Count == 1
                ? "1 transfer"
                : Downloads.Count + " transfers";
            OnPropertyChanged("HasDownloads");
            OnPropertyChanged("ShowEmpty");
            RefreshGlobalState();

            if (_selectedDownload != null && !Downloads.Contains(_selectedDownload))
            {
                DownloadEntryViewModel replacement = null;
                if (e.Action == NotifyCollectionChangedAction.Remove
                    && e.OldStartingIndex >= 0
                    && Downloads.Count > 0)
                {
                    // Pick the row that moved into the removed row's place,
                    // else the one above it, else the preferred active row.
                    var index = Math.Min(e.OldStartingIndex, Downloads.Count - 1);
                    replacement = Downloads[index];
                }

                SelectedDownload = replacement ?? SelectPreferredDownload();
            }
            else if (_selectedDownload == null && Downloads.Count > 0)
            {
                SelectedDownload = SelectPreferredDownload();
            }
        }

        private DownloadEntryViewModel SelectPreferredDownload()
        {
            if (Downloads.Count == 0)
            {
                return null;
            }

            return Downloads.FirstOrDefault(entry =>
                       entry.State == TorrentTransferState.Downloading
                       || entry.State == TorrentTransferState.Starting
                       || entry.State == TorrentTransferState.Verifying
                       || entry.State == TorrentTransferState.Paused
                       || entry.State == TorrentTransferState.Scheduled)
                   ?? Downloads[0];
        }

        private void OnSelectedDownloadChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == "State"
                || e.PropertyName == "CanPauseResume"
                || e.PropertyName == "IsPaused"
                || e.PropertyName == "IsResumable")
            {
                PauseResumeCommand.RaiseCanExecuteChanged();
                OnPropertyChanged("PauseResumeText");
            }
        }

        private async Task ToggleAsync()
        {
            var entry = SelectedDownload;
            if (entry == null)
            {
                return;
            }

            var wasPaused = entry.IsResumable;
            var changed = await _downloads.ToggleAsync(entry);
            if (changed)
            {
                OnPropertyChanged("PauseResumeText");
                PauseResumeCommand.RaiseCanExecuteChanged();
                RefreshGlobalState();
            }
            else if (wasPaused)
            {
                _notifications.Show("That download could not be resumed.", NotificationKind.Warning);
            }
        }

        private async Task RemoveAsync()
        {
            var entry = SelectedDownload;
            if (entry == null)
            {
                return;
            }

            // Completed and failed rows can be cleared directly. A transfer
            // which is still running or paused detaches from the engine on
            // removal, so confirm it first. Its files always stay on disk.
            var active = entry.State != TorrentTransferState.Completed
                && entry.State != TorrentTransferState.Failed;
            if (active
                && !await _dialogs.ConfirmAsync(
                    "Remove download",
                    "Remove \"" + entry.Title + "\" from GameDrop?\n\n"
                    + "Files that have already been downloaded will stay in:\n"
                    + entry.SavePath,
                    "Remove",
                    "Keep"))
            {
                return;
            }

            var removed = await _downloads.RemoveAsync(entry);
            if (!removed)
            {
                if (Downloads.Contains(entry))
                {
                    SelectedDownload = entry;
                }

                RefreshGlobalState();
                return;
            }

            _notifications.Show(
                "Removed \"" + entry.Title + "\" from transfers. Downloaded files stay in the folder.",
                NotificationKind.Success);
            if (_selectedDownload == null || !Downloads.Contains(_selectedDownload))
            {
                SelectedDownload = SelectPreferredDownload();
            }

            RefreshGlobalState();
        }

        private void OpenFolder()
        {
            var entry = SelectedDownload;
            if (entry == null)
            {
                return;
            }

            try
            {
                _dialogs.OpenFolder(entry.SavePath);
            }
            catch (Exception exception)
            {
                _logger.Warn("Downloads", "The download folder could not be opened.", exception);
                _notifications.Show(
                    "The download folder could not be opened. " + exception.Message,
                    NotificationKind.Warning);
            }
        }

        private void CopyMagnet()
        {
            var entry = SelectedDownload;
            if (entry == null)
            {
                return;
            }

            var direct = entry.IsDirect;
            try
            {
                _dialogs.CopyText(entry.MagnetUri);
                _notifications.Show(
                    direct ? "Download link copied." : "Magnet link copied.",
                    NotificationKind.Success);
            }
            catch (Exception exception)
            {
                _logger.Warn(
                    "Downloads",
                    direct ? "The download link could not be copied." : "The magnet link could not be copied.",
                    exception);
                _notifications.Show(
                    direct ? "The download link could not be copied." : "The magnet link could not be copied.",
                    NotificationKind.Warning);
            }
        }

        private void ReportError(string action, Exception exception)
        {
            _logger.Error("Downloads", "Could not " + action + ".", exception);
            _notifications.Show(
                "GameDrop could not " + action + ". " + exception.Message,
                NotificationKind.Error);
        }
    }
}
