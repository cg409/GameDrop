using System;
using System.Threading.Tasks;
using System.Windows.Input;

namespace GameDrop.App.Infrastructure
{
    public sealed class AsyncRelayCommand : ICommand
    {
        private readonly Func<object, Task> _execute;
        private readonly Func<object, bool> _canExecute;
        private readonly Action<Exception> _onException;
        private bool _isExecuting;

        public AsyncRelayCommand(
            Func<Task> execute,
            Func<bool> canExecute = null,
            Action<Exception> onException = null)
            : this(
                _ => execute(),
                canExecute == null ? (Func<object, bool>)null : _ => canExecute(),
                onException)
        {
        }

        public AsyncRelayCommand(
            Func<object, Task> execute,
            Func<object, bool> canExecute = null,
            Action<Exception> onException = null)
        {
            if (execute == null)
            {
                throw new ArgumentNullException(nameof(execute));
            }

            _execute = execute;
            _canExecute = canExecute;
            _onException = onException;
        }

        public event EventHandler CanExecuteChanged;

        public bool IsExecuting
        {
            get { return _isExecuting; }
        }

        public bool CanExecute(object parameter)
        {
            if (_isExecuting)
            {
                return false;
            }

            return _canExecute == null || _canExecute(parameter);
        }

        public async void Execute(object parameter)
        {
            if (!CanExecute(parameter))
            {
                return;
            }

            _isExecuting = true;
            RaiseCanExecuteChanged();
            try
            {
                await _execute(parameter);
            }
            catch (Exception exception)
            {
                if (_onException != null)
                {
                    _onException(exception);
                }
            }
            finally
            {
                _isExecuting = false;
                RaiseCanExecuteChanged();
            }
        }

        public void RaiseCanExecuteChanged()
        {
            var handler = CanExecuteChanged;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
        }
    }
}
