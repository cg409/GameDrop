using System;
using System.Threading.Tasks;
using GameDrop.App.Infrastructure;

namespace GameDrop.App.ViewModels
{
    /// <summary>
    /// Backs the in-window confirmation/message card. The window layer renders
    /// it as a modal overlay above every other surface, so GameDrop never has
    /// to fall back to a native Windows message box.
    /// </summary>
    public sealed class InAppDialogViewModel : ObservableObject
    {
        private TaskCompletionSource<bool> _pending;
        private bool _isOpen;
        private string _eyebrow = "PLEASE CONFIRM";
        private string _title = string.Empty;
        private string _message = string.Empty;
        private string _confirmText = "OK";
        private string _cancelText = "Cancel";
        private bool _showCancel;

        public InAppDialogViewModel()
        {
            ConfirmCommand = new RelayCommand(_ => Complete(true), _ => IsOpen);
            CancelCommand = new RelayCommand(_ => Complete(false), _ => IsOpen);
        }

        public bool IsOpen
        {
            get { return _isOpen; }
            private set { SetProperty(ref _isOpen, value); }
        }

        public string Eyebrow
        {
            get { return _eyebrow; }
            private set { SetProperty(ref _eyebrow, value); }
        }

        public string Title
        {
            get { return _title; }
            private set { SetProperty(ref _title, value); }
        }

        public string Message
        {
            get { return _message; }
            private set { SetProperty(ref _message, value); }
        }

        public string ConfirmText
        {
            get { return _confirmText; }
            private set { SetProperty(ref _confirmText, value); }
        }

        public string CancelText
        {
            get { return _cancelText; }
            private set { SetProperty(ref _cancelText, value); }
        }

        public bool ShowCancel
        {
            get { return _showCancel; }
            private set { SetProperty(ref _showCancel, value); }
        }

        public RelayCommand ConfirmCommand { get; private set; }
        public RelayCommand CancelCommand { get; private set; }

        /// <summary>
        /// Shows a two-choice confirmation card and completes with true for
        /// the primary action or false when cancelled, dismissed, or replaced.
        /// </summary>
        public Task<bool> ConfirmAsync(
            string title,
            string message,
            string confirmText = "Confirm",
            string cancelText = "Cancel")
        {
            return ShowAsync(
                "PLEASE CONFIRM",
                title,
                message,
                confirmText,
                cancelText,
                true);
        }

        /// <summary>
        /// Shows a single-button message card. Completes when the card closes.
        /// </summary>
        public async Task ShowMessageAsync(
            string title,
            string message,
            string confirmText = "OK",
            string eyebrow = "GAMEDROP")
        {
            await ShowAsync(eyebrow, title, message, confirmText, null, false);
        }

        /// <summary>
        /// Dismisses the open card as a cancel. Safe to call when nothing is
        /// open.
        /// </summary>
        public void Cancel()
        {
            Complete(false);
        }

        private Task<bool> ShowAsync(
            string eyebrow,
            string title,
            string message,
            string confirmText,
            string cancelText,
            bool showCancel)
        {
            // A new dialog replaces any previous one; the earlier caller is
            // released as cancelled instead of hanging forever.
            CancelPending();

            var completion = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _pending = completion;

            Eyebrow = eyebrow;
            Title = title ?? string.Empty;
            Message = message ?? string.Empty;
            ConfirmText = confirmText ?? "OK";
            CancelText = cancelText ?? "Cancel";
            ShowCancel = showCancel;
            IsOpen = true;
            RaiseCommandStates();
            return completion.Task;
        }

        private void Complete(bool result)
        {
            if (!IsOpen)
            {
                return;
            }

            IsOpen = false;
            RaiseCommandStates();

            var pending = _pending;
            _pending = null;
            if (pending != null)
            {
                pending.TrySetResult(result);
            }
        }

        private void CancelPending()
        {
            var pending = _pending;
            _pending = null;
            if (pending != null)
            {
                pending.TrySetResult(false);
            }
        }

        private void RaiseCommandStates()
        {
            if (ConfirmCommand != null)
            {
                ConfirmCommand.RaiseCanExecuteChanged();
            }

            if (CancelCommand != null)
            {
                CancelCommand.RaiseCanExecuteChanged();
            }
        }
    }
}
