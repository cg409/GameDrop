using System;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using GameDrop.App.Infrastructure;
using GameDrop.App.Services;

namespace GameDrop.App.Views
{
    /// <summary>
    /// Small borderless dialog used by the header button, the empty-state
    /// button and Ctrl+N. It only validates the magnet URI or direct HTTP(S)
    /// link and hands it back; the real metadata work happens in the
    /// add-download dialog afterwards.
    /// </summary>
    public partial class MagnetInputWindow : Window
    {
        public MagnetInputWindow()
        {
            InitializeComponent();
            WindowCorners.Attach(this, RootCard);
            Loaded += OnLoaded;
        }

        /// <summary>
        /// The normalized magnet URI or direct HTTP(S) link once the dialog
        /// closes with true.
        /// </summary>
        public string ValidatedMagnet { get; private set; }

        /// <summary>
        /// Shows the dialog modally over <paramref name="owner"/> and returns
        /// the validated link, or null when the user cancels.
        /// </summary>
        public static string Prompt(Window owner)
        {
            var dialog = new MagnetInputWindow();
            if (owner != null && owner.IsLoaded)
            {
                dialog.Owner = owner;
                dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            return dialog.ShowDialog() == true ? dialog.ValidatedMagnet : null;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (RootCard != null && HoverMotion.AnimationsEnabled)
            {
                var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
                RootCard.Opacity = 0;
                RootCard.BeginAnimation(
                    OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease },
                    HandoffBehavior.SnapshotAndReplace);

                if (MagnetSlide != null)
                {
                    MagnetSlide.Y = 12;
                    MagnetSlide.BeginAnimation(
                        TranslateTransform.YProperty,
                        new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(270)) { EasingFunction = ease },
                        HandoffBehavior.SnapshotAndReplace);
                }
            }

            if (MagnetTextBox != null)
            {
                MagnetTextBox.Focus();
                Keyboard.Focus(MagnetTextBox);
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

        private void MagnetTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (PlaceholderText != null)
            {
                PlaceholderText.Visibility = string.IsNullOrEmpty(MagnetTextBox.Text)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (ErrorText != null && ErrorText.Visibility == Visibility.Visible)
            {
                HideError();
            }
        }

        private void MagnetTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            {
                e.Handled = true;
                TrySubmit();
                return;
            }

            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                DialogResult = false;
            }
        }

        private void Paste_Click(object sender, RoutedEventArgs e)
        {
            string text;
            try
            {
                if (!Clipboard.ContainsText())
                {
                    ShowError("The clipboard does not contain text. Copy a magnet or direct link, then press Paste.");
                    return;
                }

                text = Clipboard.GetText();
            }
            catch (Exception)
            {
                ShowError("The clipboard could not be read. Paste with Ctrl+V instead.");
                return;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                ShowError("The clipboard is empty. Copy a magnet or direct link, then press Paste.");
                return;
            }

            MagnetTextBox.Text = text.Trim();
            MagnetTextBox.CaretIndex = MagnetTextBox.Text.Length;
            MagnetTextBox.Focus();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }

        private void Review_Click(object sender, RoutedEventArgs e)
        {
            TrySubmit();
        }

        private void TrySubmit()
        {
            var raw = MagnetTextBox.Text ?? string.Empty;

            // Links copied from browser pages sometimes arrive wrapped over
            // several lines; whitespace is never valid inside a magnet URI.
            var compact = RemoveWhitespace(raw);
            if (compact.Length == 0)
            {
                ShowError("Paste a magnet or direct link first.");
                MagnetTextBox.Focus();
                return;
            }

            string normalized;
            bool isDirect;
            if (!DownloadLinkHelper.TryNormalize(compact, out normalized, out isDirect))
            {
                if (compact.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
                {
                    ShowError("That magnet link is not valid. Check that the whole link was copied.");
                }
                else if (compact.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || compact.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    ShowError("That direct download link is not valid. Check that the whole URL was copied.");
                }
                else
                {
                    ShowError("That is not a magnet or direct download link. It should start with magnet:?xt=urn:btih:… or http:// / https://");
                }

                MagnetTextBox.Focus();
                return;
            }

            ValidatedMagnet = normalized;
            DialogResult = true;
        }

        private static string RemoveWhitespace(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            var builder = new StringBuilder(value.Length);
            foreach (var character in value)
            {
                if (!char.IsWhiteSpace(character))
                {
                    builder.Append(character);
                }
            }

            return builder.ToString();
        }

        private void ShowError(string message)
        {
            ErrorText.Text = message;
            ErrorText.Visibility = Visibility.Visible;
        }

        private void HideError()
        {
            ErrorText.Visibility = Visibility.Collapsed;
            ErrorText.Text = string.Empty;
        }
    }
}
