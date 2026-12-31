using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using GameDrop.App.Infrastructure;
using GameDrop.App.Services;

namespace GameDrop.App.ViewModels
{
    public sealed class InstallSetupRequest
    {
        public InstallSetupRequest()
        {
            AllowVisualCpp = true;
            AllowDirectX = true;
            AllowRuntimes = true;
        }

        public string Title { get; set; }
        public string DownloadFolder { get; set; }
        public string DefaultInstallPath { get; set; }
        public bool IsBeforeDownload { get; set; }
        public bool IsFitGirl { get; set; }
        public bool UseEngine { get; set; }
        public bool ShowComponentChoices { get; set; }
        public bool LegacyAutoRedist { get; set; }
        public bool ShowLowMemoryOption { get; set; }
        public bool LimitMemoryTo2Gb { get; set; }
        public string ConfirmText { get; set; }
        public bool AllowVisualCpp { get; set; }
        public bool AllowDirectX { get; set; }
        public bool AllowRuntimes { get; set; }
    }

    public sealed class InstallSetupResult
    {
        public string InstallPath { get; set; }
        public bool AllowVisualCpp { get; set; }
        public bool AllowDirectX { get; set; }
        public bool AllowRuntimes { get; set; }
        public bool UacAcknowledged { get; set; }
        public bool IsBeforeDownload { get; set; }
        public bool LimitMemoryTo2Gb { get; set; }
    }

    /// <summary>
    /// Collects the install folder, optional-component permissions and UAC
    /// acknowledgement in one in-window card before a download or install.
    /// </summary>
    public sealed class InstallSetupViewModel : ObservableObject
    {
        private readonly IDialogService _dialogs;
        private TaskCompletionSource<InstallSetupResult> _pending;
        private bool _isOpen;
        private string _title = string.Empty;
        private string _eyebrow = "install setup";
        private string _subtitle = string.Empty;
        private string _installPath = string.Empty;
        private string _normalizedPath;
        private string _downloadFolder;
        private bool _allowVisualCpp = true;
        private bool _allowDirectX = true;
        private bool _allowRuntimes = true;
        private bool _showEngineRuntimes;
        private bool _showLowMemoryOption;
        private bool _limitMemoryTo2Gb;
        private bool _uacAcknowledged;
        private bool _showComponentChoices;
        private string _validationMessage = string.Empty;
        private string _confirmText = "Install now";
        private bool _isBeforeDownload;
        private bool _isFitGirl;
        private bool _useEngine;
        private bool _legacyAutoRedist;
        private bool _suppressValidation;

        public InstallSetupViewModel(IDialogService dialogs)
        {
            _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
            BrowseCommand = new RelayCommand(_ => Browse(), _ => IsOpen);
            ConfirmCommand = new RelayCommand(_ => Confirm(), _ => CanConfirm);
            CancelCommand = new RelayCommand(_ => Cancel(), _ => IsOpen);
        }

        public RelayCommand BrowseCommand { get; private set; }
        public RelayCommand ConfirmCommand { get; private set; }
        public RelayCommand CancelCommand { get; private set; }

        public bool IsOpen
        {
            get { return _isOpen; }
            private set
            {
                if (SetProperty(ref _isOpen, value))
                {
                    OnPropertyChanged("CanConfirm");
                }
            }
        }

        public string Title
        {
            get { return _title; }
            private set { SetProperty(ref _title, value); }
        }

        public string Eyebrow
        {
            get { return _eyebrow; }
            private set { SetProperty(ref _eyebrow, value); }
        }

        public string Subtitle
        {
            get { return _subtitle; }
            private set { SetProperty(ref _subtitle, value); }
        }

        public string InstallPath
        {
            get { return _installPath; }
            set
            {
                var next = value ?? string.Empty;
                if (SetProperty(ref _installPath, next))
                {
                    Validate();
                }
            }
        }

        public bool AllowVisualCpp
        {
            get { return _allowVisualCpp; }
            set { SetProperty(ref _allowVisualCpp, value); }
        }

        public bool AllowDirectX
        {
            get { return _allowDirectX; }
            set { SetProperty(ref _allowDirectX, value); }
        }

        /// <summary>
        /// Single switch used by the FitGirl install engine path: the engine
        /// either includes both Visual C++ and DirectX runtimes or skips them.
        /// </summary>
        public bool AllowRuntimes
        {
            get { return _allowRuntimes; }
            set { SetProperty(ref _allowRuntimes, value); }
        }

        public bool ShowEngineRuntimes
        {
            get { return _showEngineRuntimes; }
            private set { SetProperty(ref _showEngineRuntimes, value); }
        }

        public bool UacAcknowledged
        {
            get { return _uacAcknowledged; }
            set
            {
                if (SetProperty(ref _uacAcknowledged, value))
                {
                    Validate();
                }
            }
        }

        public bool ShowLowMemoryOption
        {
            get { return _showLowMemoryOption; }
            private set { SetProperty(ref _showLowMemoryOption, value); }
        }

        /// <summary>
        /// Opt-in retry option shown after a failed or crashed install: asks
        /// the engine to keep RAM use to about 2 GB for this attempt.
        /// </summary>
        public bool LimitMemoryTo2Gb
        {
            get { return _limitMemoryTo2Gb; }
            set { SetProperty(ref _limitMemoryTo2Gb, value); }
        }

        public bool ShowComponentChoices
        {
            get { return _showComponentChoices; }
            private set { SetProperty(ref _showComponentChoices, value); }
        }

        public string ValidationMessage
        {
            get { return _validationMessage; }
            private set
            {
                if (SetProperty(ref _validationMessage, value))
                {
                    OnPropertyChanged("HasValidationMessage");
                }
            }
        }

        public bool HasValidationMessage
        {
            get { return !string.IsNullOrWhiteSpace(_validationMessage); }
        }

        public string ConfirmText
        {
            get { return _confirmText; }
            private set { SetProperty(ref _confirmText, value); }
        }

        public bool CanConfirm
        {
            get { return IsOpen && _normalizedPath != null && UacAcknowledged; }
        }

        public async Task<InstallSetupResult> OpenAsync(InstallSetupRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (_pending != null)
            {
                Cancel();
            }

            _suppressValidation = true;
            Title = string.IsNullOrWhiteSpace(request.Title) ? "GameDrop install" : request.Title.Trim();
            _downloadFolder = request.DownloadFolder;
            _isBeforeDownload = request.IsBeforeDownload;
            _isFitGirl = request.IsFitGirl;
            _useEngine = request.UseEngine && request.IsFitGirl;
            _legacyAutoRedist = request.LegacyAutoRedist;
            ShowEngineRuntimes = _useEngine;
            ShowLowMemoryOption = _useEngine && !request.IsBeforeDownload && request.ShowLowMemoryOption;
            LimitMemoryTo2Gb = ShowLowMemoryOption && request.LimitMemoryTo2Gb;
            _showComponentChoices = !_useEngine && request.ShowComponentChoices && !request.LegacyAutoRedist;
            ShowComponentChoices = _showComponentChoices;
            Eyebrow = request.IsBeforeDownload ? "install setup" : "silent install";
            Subtitle = BuildSubtitle(request);
            InstallPath = !string.IsNullOrWhiteSpace(request.DefaultInstallPath)
                ? request.DefaultInstallPath
                : InstallPathHelper.BuildDefaultInstallPath(request.Title, request.DownloadFolder);
            AllowVisualCpp = request.AllowVisualCpp;
            AllowDirectX = request.AllowDirectX;
            AllowRuntimes = request.AllowRuntimes;
            UacAcknowledged = false;
            ConfirmText = string.IsNullOrWhiteSpace(request.ConfirmText)
                ? (request.IsBeforeDownload ? "Download and install" : "Install now")
                : request.ConfirmText;
            _suppressValidation = false;

            var completion = new TaskCompletionSource<InstallSetupResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending = completion;
            IsOpen = true;
            Validate();
            RaiseCommandStates();
            return await completion.Task;
        }

        public void CancelFromWindow()
        {
            Cancel();
        }

        private string BuildSubtitle(InstallSetupRequest request)
        {
            var name = string.IsNullOrWhiteSpace(request.Title) ? "this game" : "\"" + request.Title.Trim() + "\"";
            if (request.IsBeforeDownload)
            {
                return "Choose where " + name + " installs. GameDrop saves these answers and starts the installation as soon as the download finishes.";
            }

            if (_useEngine)
            {
                return "Choose where " + name + " installs and whether its Visual C++ and DirectX runtimes are included.";
            }

            return "Choose where " + name + " installs and which optional components the installer may download.";
        }

        private void Browse()
        {
            if (!IsOpen)
            {
                return;
            }

            var initial = _normalizedPath;
            if (string.IsNullOrWhiteSpace(initial) && !string.IsNullOrWhiteSpace(_installPath))
            {
                try
                {
                    initial = System.IO.Path.GetDirectoryName(_installPath.Trim());
                }
                catch (Exception)
                {
                    initial = null;
                }
            }

            var picked = _dialogs.PickFolder(
                "Choose install folder",
                "Select the folder where the game should be installed",
                initial);
            if (!string.IsNullOrWhiteSpace(picked))
            {
                InstallPath = picked;
            }
        }

        private void Confirm()
        {
            if (!CanConfirm || _pending == null)
            {
                return;
            }

            var completion = _pending;
            _pending = null;
            var result = new InstallSetupResult
            {
                InstallPath = _normalizedPath,
                AllowVisualCpp = _useEngine ? _allowRuntimes : _allowVisualCpp,
                AllowDirectX = _useEngine ? _allowRuntimes : _allowDirectX,
                AllowRuntimes = _useEngine ? _allowRuntimes : (_allowVisualCpp || _allowDirectX),
                UacAcknowledged = true,
                IsBeforeDownload = _isBeforeDownload,
                LimitMemoryTo2Gb = _showLowMemoryOption && _limitMemoryTo2Gb
            };
            IsOpen = false;
            RaiseCommandStates();
            completion.TrySetResult(result);
        }

        private void Cancel()
        {
            if (_pending == null)
            {
                IsOpen = false;
                return;
            }

            var completion = _pending;
            _pending = null;
            IsOpen = false;
            RaiseCommandStates();
            completion.TrySetResult(null);
        }

        private void Validate()
        {
            if (_suppressValidation)
            {
                return;
            }

            string normalized;
            string pathError;
            var pathOk = InstallPathHelper.TryNormalize(_installPath, out normalized, out pathError);
            if (pathOk && InstallPathHelper.IsSameOrInside(normalized, _downloadFolder))
            {
                pathOk = false;
                pathError = "Choose an install folder outside the download folder.";
            }

            _normalizedPath = pathOk ? normalized : null;

            if (!pathOk)
            {
                ValidationMessage = pathError ?? "Choose an install folder.";
            }
            else if (!UacAcknowledged)
            {
                ValidationMessage = "Tick the administrator permission box to continue.";
            }
            else
            {
                ValidationMessage = string.Empty;
            }

            OnPropertyChanged("CanConfirm");
            if (ConfirmCommand != null)
            {
                ConfirmCommand.RaiseCanExecuteChanged();
            }
        }

        private void RaiseCommandStates()
        {
            BrowseCommand.RaiseCanExecuteChanged();
            ConfirmCommand.RaiseCanExecuteChanged();
            CancelCommand.RaiseCanExecuteChanged();
        }
    }
}
