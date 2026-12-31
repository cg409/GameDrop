using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using GameDrop.App.Infrastructure;

namespace GameDrop.App.Views
{
    public partial class TorrentAddView : UserControl
    {
        private static readonly TimeSpan LoadingRingDuration = TimeSpan.FromSeconds(1.15);
        private static readonly TimeSpan StartingRingDuration = TimeSpan.FromSeconds(0.9);

        public TorrentAddView()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            LoadingPanel.IsVisibleChanged += OnLoadingVisibilityChanged;
            StartingOverlay.IsVisibleChanged += OnStartingVisibilityChanged;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            UpdateMotion();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            StopLoadingMotion();
            StopStartingMotion();
        }

        private void OnLoadingVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (LoadingPanel.IsVisible)
            {
                StartLoadingMotion();
            }
            else
            {
                StopLoadingMotion();
            }
        }

        private void OnStartingVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (StartingOverlay.IsVisible)
            {
                StartStartingMotion();
            }
            else
            {
                StopStartingMotion();
            }
        }

        private void UpdateMotion()
        {
            if (LoadingPanel.IsVisible)
            {
                StartLoadingMotion();
            }
            else
            {
                StopLoadingMotion();
            }

            if (StartingOverlay.IsVisible)
            {
                StartStartingMotion();
            }
            else
            {
                StopStartingMotion();
            }
        }

        private void StartLoadingMotion()
        {
            if (!HoverMotion.AnimationsEnabled)
            {
                StopLoadingMotion();
                return;
            }

            LoadingRingRotate.BeginAnimation(
                RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, LoadingRingDuration)
                {
                    RepeatBehavior = RepeatBehavior.Forever
                },
                HandoffBehavior.SnapshotAndReplace);

            // A short marquee with a pause at the end reads as "working", not
            // as a progress bar that is stuck at one position.
            var marquee = new DoubleAnimationUsingKeyFrames
            {
                Duration = TimeSpan.FromSeconds(2.1),
                RepeatBehavior = RepeatBehavior.Forever
            };
            marquee.KeyFrames.Add(new LinearDoubleKeyFrame(
                -96,
                KeyTime.FromTimeSpan(TimeSpan.Zero)));
            marquee.KeyFrames.Add(new LinearDoubleKeyFrame(
                240,
                KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.45))));
            marquee.KeyFrames.Add(new LinearDoubleKeyFrame(
                240,
                KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.1))));
            LoadingBarSlide.BeginAnimation(
                TranslateTransform.XProperty,
                marquee,
                HandoffBehavior.SnapshotAndReplace);
        }

        private void StopLoadingMotion()
        {
            LoadingRingRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            LoadingBarSlide.BeginAnimation(TranslateTransform.XProperty, null);
            LoadingRingRotate.Angle = 0;
            LoadingBarSlide.X = 72;
        }

        private void StartStartingMotion()
        {
            if (!HoverMotion.AnimationsEnabled)
            {
                StopStartingMotion();
                return;
            }

            StartingRingRotate.BeginAnimation(
                RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, StartingRingDuration)
                {
                    RepeatBehavior = RepeatBehavior.Forever
                },
                HandoffBehavior.SnapshotAndReplace);

            StartingPulse.BeginAnimation(
                OpacityProperty,
                new DoubleAnimation(0.55, 1, TimeSpan.FromSeconds(0.9))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                },
                HandoffBehavior.SnapshotAndReplace);
        }

        private void StopStartingMotion()
        {
            StartingRingRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            StartingPulse.BeginAnimation(OpacityProperty, null);
            StartingRingRotate.Angle = 0;
            StartingPulse.Opacity = 1;
        }
    }
}
