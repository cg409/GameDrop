using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using GameDrop.App.ViewModels;

namespace GameDrop.App.Views
{
    /// <summary>
    /// Visual card for <see cref="InstallSetupViewModel"/>. Puts keyboard
    /// focus on the install folder when the card opens so the user can type
    /// or browse straight away.
    /// </summary>
    public partial class InstallSetupView : UserControl
    {
        private InstallSetupViewModel _setup;

        public InstallSetupView()
        {
            InitializeComponent();
            DataContextChanged += OnDataContextChanged;
            IsVisibleChanged += OnIsVisibleChanged;
            Loaded += (sender, args) => FocusInitialField();
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_setup != null)
            {
                _setup.PropertyChanged -= OnSetupPropertyChanged;
            }

            _setup = e.NewValue as InstallSetupViewModel;
            if (_setup != null)
            {
                _setup.PropertyChanged += OnSetupPropertyChanged;
            }
        }

        private void OnSetupPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (string.Equals(e.PropertyName, "IsOpen", StringComparison.Ordinal)
                && _setup != null
                && _setup.IsOpen)
            {
                FocusInitialField();
            }
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (IsVisible)
            {
                FocusInitialField();
            }
        }

        private void FocusInitialField()
        {
            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    if (_setup == null || !_setup.IsOpen || !IsVisible)
                    {
                        return;
                    }

                    if (InstallPathBox != null && InstallPathBox.IsVisible)
                    {
                        Keyboard.Focus(InstallPathBox);
                        InstallPathBox.SelectAll();
                    }
                }),
                DispatcherPriority.Input);
        }
    }
}
