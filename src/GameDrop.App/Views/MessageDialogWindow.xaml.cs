using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GameDrop.App.Infrastructure;

namespace GameDrop.App.Views
{
    public enum MessageDialogKind
    {
        Information = 0,
        Warning,
        Error
    }

    /// <summary>
    /// Borderless, GameDrop-branded replacement for native Windows message
    /// boxes. Used only when the main window cannot host the in-window dialog
    /// overlay: startup failures, an unreachable running instance, and the
    /// last-resort dispatcher exception notice.
    /// </summary>
    public partial class MessageDialogWindow : Window
    {
        public MessageDialogWindow()
            : this("GameDrop", string.Empty, MessageDialogKind.Information, "OK")
        {
        }

        private MessageDialogWindow(
            string title,
            string message,
            MessageDialogKind kind,
            string buttonText)
        {
            InitializeComponent();
            WindowCorners.Attach(this, RootCard);
            Title = string.IsNullOrWhiteSpace(title) ? "GameDrop" : title;
            TitleBlock.Text = Title;
            MessageBlock.Text = message ?? string.Empty;
            OkButtonText.Text = string.IsNullOrWhiteSpace(buttonText) ? "OK" : buttonText;
            ApplyKind(kind);
            Loaded += OnLoaded;
        }

        /// <summary>
        /// Shows a styled message window and blocks until it is dismissed.
        /// Never throws: a failure to present the notice must not mask the
        /// original error.
        /// </summary>
        public static bool Show(
            string title,
            string message,
            MessageDialogKind kind = MessageDialogKind.Information,
            Window owner = null,
            string buttonText = "OK")
        {
            try
            {
                var dialog = new MessageDialogWindow(title, message, kind, buttonText);
                if (owner != null && owner.IsVisible && !ReferenceEquals(owner, dialog))
                {
                    dialog.Owner = owner;
                    dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                    dialog.ShowInTaskbar = false;
                }
                else
                {
                    dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                    dialog.ShowInTaskbar = true;
                }

                dialog.ShowDialog();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void ApplyKind(MessageDialogKind kind)
        {
            if (kind == MessageDialogKind.Error)
            {
                EyebrowBlock.Text = "GameDrop · Problem";
                IconBadge.Background = (Brush)FindResource("AccentSurfaceBrush");
                IconBadge.BorderBrush = (Brush)FindResource("AccentBorderBrush");
                IconGlyph.Stroke = (Brush)FindResource("AccentBrush");
                IconGlyph.Data = (Geometry)FindResource("IconAlert");
                return;
            }

            if (kind == MessageDialogKind.Warning)
            {
                EyebrowBlock.Text = "GameDrop · Heads up";
                EyebrowBlock.Foreground = (Brush)FindResource("TextMutedBrush");
                IconBadge.Background = (Brush)FindResource("WarningSurfaceBrush");
                IconBadge.BorderBrush = (Brush)FindResource("WarningBrush");
                IconGlyph.Stroke = (Brush)FindResource("WarningBrush");
                IconGlyph.Data = (Geometry)FindResource("IconAlert");
                return;
            }

            EyebrowBlock.Text = "GameDrop";
            IconBadge.Background = (Brush)FindResource("InfoSurfaceBrush");
            IconBadge.BorderBrush = (Brush)FindResource("InfoBrush");
            IconGlyph.Stroke = (Brush)FindResource("InfoBrush");
            IconGlyph.Data = (Geometry)FindResource("IconInfo");
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (RootCard == null)
            {
                return;
            }

            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    if (OkButton != null)
                    {
                        Keyboard.Focus(OkButton);
                    }
                }),
                DispatcherPriority.Input);

            if (!HoverMotion.AnimationsEnabled)
            {
                RootCard.Opacity = 1;
                if (MessageSlide != null)
                {
                    MessageSlide.Y = 0;
                }

                return;
            }

            var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
            RootCard.Opacity = 0;
            RootCard.BeginAnimation(
                OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease },
                HandoffBehavior.SnapshotAndReplace);

            if (MessageSlide != null)
            {
                MessageSlide.Y = 12;
                MessageSlide.BeginAnimation(
                    TranslateTransform.YProperty,
                    new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease },
                    HandoffBehavior.SnapshotAndReplace);
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
                return;
            }

            base.OnKeyDown(e);
        }

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
