using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using GameDrop.App.Infrastructure;

namespace GameDrop.App.Views
{
    /// <summary>
    /// First-run question that decides whether GameDrop registers itself as
    /// the magnet: handler. The window only reports the answer; registering or
    /// removing the handler is handled by <see cref="App"/> and Settings.
    /// </summary>
    public partial class MagnetSetupWindow : Window
    {
        public MagnetSetupWindow()
        {
            InitializeComponent();
            WindowCorners.Attach(this, RootCard);
            Loaded += OnLoaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (RootCard == null)
            {
                return;
            }

            if (!HoverMotion.AnimationsEnabled)
            {
                RootCard.Opacity = 1;
                if (MagnetSlide != null)
                {
                    MagnetSlide.Y = 0;
                }

                return;
            }

            var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
            RootCard.Opacity = 0;
            RootCard.BeginAnimation(
                OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease },
                HandoffBehavior.SnapshotAndReplace);

            if (MagnetSlide != null)
            {
                MagnetSlide.Y = 12;
                MagnetSlide.BeginAnimation(
                    TranslateTransform.YProperty,
                    new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease },
                    HandoffBehavior.SnapshotAndReplace);
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
                e.Handled = true;
                return;
            }

            base.OnKeyDown(e);
        }

        private void NotNow_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }

        private void TurnOn_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
        }
    }
}
