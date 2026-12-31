using System;
using System.Windows.Threading;

namespace GameDrop.App.Infrastructure
{
    public enum NotificationKind
    {
        Information = 0,
        Success,
        Warning,
        Error
    }

    public sealed class NotificationService : ObservableObject
    {
        private readonly DispatcherTimer _timer;
        private string _message;
        private NotificationKind _kind;
        private bool _isVisible;

        public NotificationService()
        {
            _timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(6)
            };
            _timer.Tick += (sender, args) =>
            {
                _timer.Stop();
                IsVisible = false;
            };
        }

        public string Message
        {
            get { return _message; }
            private set { SetProperty(ref _message, value); }
        }

        public NotificationKind Kind
        {
            get { return _kind; }
            private set { SetProperty(ref _kind, value); }
        }

        public bool IsVisible
        {
            get { return _isVisible; }
            private set { SetProperty(ref _isVisible, value); }
        }

        public void Show(string message, NotificationKind kind = NotificationKind.Information)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            Message = message;
            Kind = kind;
            IsVisible = true;
            _timer.Stop();
            _timer.Start();
        }

        public void Hide()
        {
            _timer.Stop();
            IsVisible = false;
        }
    }
}
