using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using GameDrop.App.ViewModels;

namespace GameDrop.App.Views
{
    public partial class SettingsView : UserControl
    {
        private SettingsViewModel _viewModel;

        public SettingsView()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            DataContextChanged += OnDataContextChanged;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Attach(DataContext as SettingsViewModel);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            Attach(null);
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (IsLoaded)
            {
                Attach(e.NewValue as SettingsViewModel);
            }
        }

        private void Attach(SettingsViewModel viewModel)
        {
            if (ReferenceEquals(_viewModel, viewModel))
            {
                return;
            }

            if (_viewModel != null)
            {
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            }

            _viewModel = viewModel;
            if (_viewModel != null)
            {
                _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            }
        }

        private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (string.Equals(e.PropertyName, "SelectedCategory", StringComparison.Ordinal)
                && CategoryScroll != null)
            {
                CategoryScroll.ScrollToTop();
            }
        }
    }
}
