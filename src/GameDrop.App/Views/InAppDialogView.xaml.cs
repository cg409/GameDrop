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
    /// Visual card for <see cref="InAppDialogViewModel"/>. Moves keyboard
    /// focus onto the safe choice (Cancel when present, otherwise the single
    /// action button) whenever the card opens.
    /// </summary>
    public partial class InAppDialogView : UserControl
    {
        private InAppDialogViewModel _dialog;

        public InAppDialogView()
        {
            InitializeComponent();
            DataContextChanged += OnDataContextChanged;
            IsVisibleChanged += OnIsVisibleChanged;
            Loaded += (sender, args) => FocusInitialButton();
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_dialog != null)
            {
                _dialog.PropertyChanged -= OnDialogPropertyChanged;
            }

            _dialog = e.NewValue as InAppDialogViewModel;
            if (_dialog != null)
            {
                _dialog.PropertyChanged += OnDialogPropertyChanged;
            }
        }

        private void OnDialogPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (string.Equals(e.PropertyName, "IsOpen", StringComparison.Ordinal) && _dialog != null && _dialog.IsOpen)
            {
                FocusInitialButton();
            }
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (IsVisible)
            {
                FocusInitialButton();
            }
        }

        private void FocusInitialButton()
        {
            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    if (_dialog == null || !_dialog.IsOpen || !IsVisible)
                    {
                        return;
                    }

                    var target = CancelButton != null && CancelButton.IsVisible
                        ? (IInputElement)CancelButton
                        : ConfirmButton;
                    if (target != null)
                    {
                        Keyboard.Focus(target);
                    }
                }),
                DispatcherPriority.Input);
        }
    }
}
