using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using GameDrop.App.Infrastructure;
using GameDrop.App.ViewModels;

namespace GameDrop.App.Views
{
    public partial class DownloadPortalView : UserControl
    {
        private DownloadPortalViewModel _viewModel;
        private int _detailGeneration;

        public DownloadPortalView()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            DataContextChanged += OnDataContextChanged;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            AttachViewModel(DataContext as DownloadPortalViewModel);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            AttachViewModel(null);
            _detailGeneration++;
            ResetDetail();
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            AttachViewModel(e.NewValue as DownloadPortalViewModel);
        }

        private void AttachViewModel(DownloadPortalViewModel viewModel)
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
            if (string.Equals(e.PropertyName, "SelectedDownload", StringComparison.Ordinal))
            {
                AnimateDetailIn();
            }
        }

        /// <summary>
        /// Switching transfers swaps the whole detail pane; a short
        /// fade-and-rise keeps the selection change readable instead of
        /// flashing new content in.
        /// </summary>
        private void AnimateDetailIn()
        {
            if (DownloadDetailHost == null)
            {
                return;
            }

            var generation = ++_detailGeneration;
            if (!HoverMotion.AnimationsEnabled)
            {
                ResetDetail();
                return;
            }

            var translate = MotionTransformCache.Get(DownloadDetailHost).Translate;
            translate.Y = 10;
            DownloadDetailHost.Opacity = 0;

            var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
            var slide = new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd
            };
            slide.Completed += (sender, args) =>
            {
                if (generation == _detailGeneration && DownloadDetailHost != null)
                {
                    translate.BeginAnimation(TranslateTransform.YProperty, null);
                    translate.Y = 0;
                }
            };
            translate.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);

            var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd
            };
            fade.Completed += (sender, args) =>
            {
                if (generation == _detailGeneration && DownloadDetailHost != null)
                {
                    DownloadDetailHost.BeginAnimation(OpacityProperty, null);
                    DownloadDetailHost.Opacity = 1;
                }
            };
            DownloadDetailHost.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        }

        private void ResetDetail()
        {
            if (DownloadDetailHost == null)
            {
                return;
            }

            var translate = MotionTransformCache.Get(DownloadDetailHost).Translate;
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.Y = 0;
            DownloadDetailHost.BeginAnimation(OpacityProperty, null);
            DownloadDetailHost.Opacity = 1;
        }
    }
}
