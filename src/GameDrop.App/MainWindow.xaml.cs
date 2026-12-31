using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using GameDrop.App.Infrastructure;
using GameDrop.App.ViewModels;

namespace GameDrop.App
{
    public partial class MainWindow : Window
    {
        private const int ExtendedStyleIndex = -20;
        private const int TopmostExtendedStyle = 0x00000008;
        private const uint NoMoveNoSizeNoActivate = 0x0013;
        private const int WmGetMinMaxInfo = 0x0024;
        private const uint MonitorDefaultToNearest = 0x00000002;
        private const int DwmwaTransitionsForceDisabled = 3;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;

        private static readonly IntPtr NotTopmost = new IntPtr(-2);

        private MainViewModel _main;
        private HwndSource _windowSource;
        private bool _allowClose;
        private bool _closePromptOpen;

        // Windows 11 animates a WindowState change by stepping the DWM frame
        // over the screen array. A borderless shell reflows on every step, so
        // the transition reads as a shudder. Maximizing is therefore emulated
        // with a single work-area-sized SetWindowPos while WindowState stays
        // Normal; the flag below remembers it so the title bar can toggle and
        // drag like a real maximized window.
        private bool _isEmulatedMaximized;
        private bool _hasRestoreBounds;
        private NativeRect _restoreBounds;
        private bool _pendingRestoreDrag;
        private Point _dragOrigin;

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr handle, int index);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(
            IntPtr handle,
            IntPtr insertAfter,
            int x,
            int y,
            int width,
            int height,
            uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr handle, out NativeRect rect);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(
            IntPtr handle,
            int attribute,
            ref int value,
            int valueSize);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MinMaxInfo
        {
            public NativePoint Reserved;
            public NativePoint MaxSize;
            public NativePoint MaxPosition;
            public NativePoint MinTrackSize;
            public NativePoint MaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public int Size;
            public NativeRect Monitor;
            public NativeRect Work;
            public int Flags;
        }

        public MainWindow()
        {
            InitializeComponent();
            SourceInitialized += OnSourceInitialized;
            StateChanged += OnWindowStateChanged;
            SizeChanged += OnWindowBoundsChanged;
            LocationChanged += OnWindowBoundsChanged;
            DataContextChanged += OnDataContextChanged;
            PreviewKeyDown += OnPreviewKeyDown;
            Loaded += OnWindowLoaded;
            Closed += OnWindowClosed;
            Activated += OnWindowActivated;
            FitToDesktop();
            ApplyMaximizedChrome();
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            ApplyMaximizedChrome();

            _windowSource = HwndSource.FromHwnd(handle);
            if (_windowSource != null)
            {
                _windowSource.AddHook(WindowProc);
            }

            // Best-effort: ask DWM to skip non-client transitions on systems
            // that honour the flag. The emulated maximize below never asks for
            // a WindowState transition in the first place, so this is only a
            // fallback for OS-initiated changes such as Aero snap.
            try
            {
                var disabled = 1;
                DwmSetWindowAttribute(
                    handle,
                    DwmwaTransitionsForceDisabled,
                    ref disabled,
                    sizeof(int));
            }
            catch (Exception)
            {
                // The window still works when DWM attributes are unavailable.
            }
        }

        /// <summary>
        /// Lets the window close without the active-install warning. Used only
        /// after the user confirmed "Close anyway" and by Windows when the
        /// session is ending (shutdown or logoff must never be blocked).
        /// </summary>
        public void AllowCloseWithoutPrompt()
        {
            _allowClose = true;
        }

        /// <summary>
        /// Warns before closing while any installation is queued or running:
        /// the elevated helper keeps writing files after the window is gone.
        /// Downloads alone are safe to interrupt and never trigger the card.
        /// Every close path (title bar button, Alt+F4, taskbar, system menu)
        /// ends up here. The prompt reuses the in-window dialog card; Esc,
        /// the scrim and "Keep installing" all leave the app open.
        /// </summary>
        protected override void OnClosing(CancelEventArgs e)
        {
            var main = _main;
            var downloaded = main != null ? main.DownloadedFiles : null;
            if (_allowClose || downloaded == null || !downloaded.HasActiveInstalls)
            {
                base.OnClosing(e);
                return;
            }

            e.Cancel = true;
            base.OnClosing(e);
            if (_closePromptOpen)
            {
                return;
            }

            _closePromptOpen = true;
            _ = ConfirmCloseWithActiveInstallsAsync(downloaded);
        }

        private async Task ConfirmCloseWithActiveInstallsAsync(DownloadedFilesViewModel downloaded)
        {
            try
            {
                var confirmed = await InstallCloseGuard.ConfirmCloseAsync(
                    downloaded.HasActiveInstalls,
                    () => _allowClose,
                    downloaded.GetActiveInstallTitles(),
                    (title, message, confirmText, cancelText) =>
                    {
                        var main = _main;
                        if (main == null)
                        {
                            return Task.FromResult(false);
                        }

                        return main.Dialog.ConfirmAsync(title, message, confirmText, cancelText);
                    });
                if (confirmed)
                {
                    _allowClose = true;
                    Close();
                }
            }
            catch (Exception)
            {
                // A failed prompt never closes the window while an install is
                // still active; the user can simply try again.
            }
            finally
            {
                _closePromptOpen = false;
            }
        }

        private void OnWindowClosed(object sender, EventArgs e)
        {
            if (_main != null)
            {
                _main.PropertyChanged -= OnMainPropertyChanged;
                _main.Notifications.PropertyChanged -= OnNotificationPropertyChanged;
                _main = null;
            }

            if (_windowSource != null)
            {
                _windowSource.RemoveHook(WindowProc);
                _windowSource = null;
            }
        }

        private IntPtr WindowProc(
            IntPtr hwnd,
            int message,
            IntPtr wParam,
            IntPtr lParam,
            ref bool handled)
        {
            if (message != WmGetMinMaxInfo)
            {
                return IntPtr.Zero;
            }

            // WindowChrome expands a borderless window by its resize border
            // when maximized, which pushed the frame six pixels past the
            // monitor and over the taskbar. Pin the maximized bounds to the
            // monitor work area so the chrome never leaves the desktop.
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
            {
                return IntPtr.Zero;
            }

            var bounds = (MinMaxInfo)Marshal.PtrToStructure(lParam, typeof(MinMaxInfo));
            bounds.MaxPosition.X = info.Work.Left - info.Monitor.Left;
            bounds.MaxPosition.Y = info.Work.Top - info.Monitor.Top;
            bounds.MaxSize.X = info.Work.Right - info.Work.Left;
            bounds.MaxSize.Y = info.Work.Bottom - info.Work.Top;
            Marshal.StructureToPtr(bounds, lParam, true);
            handled = true;
            return IntPtr.Zero;
        }

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            EnsureNotTopmost();
            AnimateWorkspaceIn();
        }

        /// <summary>
        /// The workspace fades and rises once on launch so the window settles
        /// in instead of popping onto the desktop.
        /// </summary>
        private void AnimateWorkspaceIn()
        {
            if (PageHost == null)
            {
                return;
            }

            if (!HoverMotion.AnimationsEnabled)
            {
                PageHost.BeginAnimation(OpacityProperty, null);
                PageHost.Opacity = 1;
                return;
            }

            var shared = MotionTransformCache.Get(PageHost);
            var translate = shared.Translate;
            translate.Y = 10;

            var settle = new QuarticEase { EasingMode = EasingMode.EaseOut };
            PageHost.BeginAnimation(
                OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                },
                HandoffBehavior.SnapshotAndReplace);
            var slide = new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(360))
            {
                EasingFunction = settle
            };
            slide.Completed += (animation, args) =>
            {
                if (PageHost != null)
                {
                    translate.BeginAnimation(TranslateTransform.YProperty, null);
                    translate.Y = 0;
                }
            };
            translate.BeginAnimation(
                TranslateTransform.YProperty,
                slide,
                HandoffBehavior.SnapshotAndReplace);
        }

        /// <summary>
        /// GameDrop is a normal desktop window. A stale always-on-top flag
        /// (for example left by an external capture tool) would pin it over
        /// every other app, so it is cleared once when the window loads.
        /// </summary>
        private void EnsureNotTopmost()
        {
            try
            {
                var handle = new WindowInteropHelper(this).Handle;
                if (handle == IntPtr.Zero)
                {
                    return;
                }

                if ((GetWindowLong(handle, ExtendedStyleIndex) & TopmostExtendedStyle) == 0)
                {
                    return;
                }

                SetWindowPos(handle, NotTopmost, 0, 0, 0, 0, NoMoveNoSizeNoActivate);
                Topmost = false;
            }
            catch (Exception)
            {
                // Z-order is cosmetic; never block startup over it.
            }
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_main != null)
            {
                _main.PropertyChanged -= OnMainPropertyChanged;
                _main.Notifications.PropertyChanged -= OnNotificationPropertyChanged;
                _main.Dialog.PropertyChanged -= OnDialogPropertyChanged;
            }

            _main = e.NewValue as MainViewModel;
            if (_main != null)
            {
                _main.PropertyChanged += OnMainPropertyChanged;
                _main.Notifications.PropertyChanged += OnNotificationPropertyChanged;
                _main.Dialog.PropertyChanged += OnDialogPropertyChanged;
            }

            UpdateSettingsOverlay();
            UpdateTorrentDialog();
            UpdateInstallSetupOverlay();
            UpdateDialogOverlay();
            UpdateNotificationToast(_main != null && _main.Notifications.IsVisible);
        }

        private void OnDialogPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (string.Equals(e.PropertyName, "IsOpen", StringComparison.Ordinal))
            {
                UpdateDialogOverlay();
            }
        }

        private void OnMainPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (string.Equals(e.PropertyName, "IsSettingsOpen", StringComparison.Ordinal))
            {
                UpdateSettingsOverlay();
                return;
            }

            if (string.Equals(e.PropertyName, "IsTorrentDialogOpen", StringComparison.Ordinal))
            {
                UpdateTorrentDialog();
                return;
            }

            if (string.Equals(e.PropertyName, "IsInstallSetupOpen", StringComparison.Ordinal))
            {
                UpdateInstallSetupOverlay();
            }
        }

        private void OnNotificationPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (!string.Equals(e.PropertyName, "IsVisible", StringComparison.Ordinal))
            {
                return;
            }

            UpdateNotificationToast(_main != null && _main.Notifications.IsVisible);
        }

        private void OnWindowActivated(object sender, EventArgs e)
        {
            // Returning from a folder picker should refresh the download
            // folder shown in the open settings card.
            if (_main != null && _main.IsSettingsOpen)
            {
                _main.Settings.OnActivatedAsync();
            }
        }

        /// <summary>
        /// The bubble rises and fades in when a notification arrives and
        /// sinks away before it is collapsed, so the result of an action reads
        /// as a soft pop-up rather than a panel that snaps away. Every
        /// transition starts from the bubble's current animated pose, so a
        /// second notification arriving mid-fade reverses smoothly instead
        /// of blinking back to transparent. Reduced-motion users get the
        /// instant show/hide.
        /// </summary>
        private void UpdateNotificationToast(bool show)
        {
            if (NotificationToast == null || NotificationToastSlide == null)
            {
                return;
            }

            if (show)
            {
                var wasVisible = NotificationToast.Visibility == Visibility.Visible;
                NotificationToast.Visibility = Visibility.Visible;

                if (!HoverMotion.AnimationsEnabled)
                {
                    NotificationToast.BeginAnimation(OpacityProperty, null);
                    NotificationToastSlide.BeginAnimation(TranslateTransform.YProperty, null);
                    NotificationToast.Opacity = 1;
                    NotificationToastSlide.Y = 0;
                    return;
                }

                var fromOpacity = wasVisible ? Clamp01(NotificationToast.Opacity) : 0d;
                var fromY = wasVisible ? NotificationToastSlide.Y : 10d;
                NotificationToastSlide.Y = fromY;
                var settle = new QuarticEase { EasingMode = EasingMode.EaseOut };
                NotificationToast.BeginAnimation(
                    OpacityProperty,
                    new DoubleAnimation(fromOpacity, 1, TimeSpan.FromMilliseconds(220))
                    {
                        EasingFunction = settle
                    },
                    HandoffBehavior.SnapshotAndReplace);
                NotificationToastSlide.BeginAnimation(
                    TranslateTransform.YProperty,
                    new DoubleAnimation(fromY, 0, TimeSpan.FromMilliseconds(280))
                    {
                        EasingFunction = settle
                    },
                    HandoffBehavior.SnapshotAndReplace);
                return;
            }

            if (NotificationToast.Visibility != Visibility.Visible)
            {
                return;
            }

            if (!HoverMotion.AnimationsEnabled)
            {
                HideNotificationToast();
                return;
            }

            var leave = new CubicEase { EasingMode = EasingMode.EaseIn };
            var fromOpacity2 = Clamp01(NotificationToast.Opacity);
            var fromY2 = NotificationToastSlide.Y;
            var fade = new DoubleAnimation(fromOpacity2, 0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = leave
            };
            fade.Completed += (sender, args) =>
            {
                if (_main == null || !_main.Notifications.IsVisible)
                {
                    HideNotificationToast();
                }
            };

            NotificationToast.BeginAnimation(
                OpacityProperty,
                fade,
                HandoffBehavior.SnapshotAndReplace);
            NotificationToastSlide.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(fromY2, 8, TimeSpan.FromMilliseconds(200))
                {
                    EasingFunction = leave
                },
                HandoffBehavior.SnapshotAndReplace);
        }

        private static double Clamp01(double value)
        {
            if (double.IsNaN(value))
            {
                return 0;
            }

            return value < 0 ? 0 : value > 1 ? 1 : value;
        }

        private void HideNotificationToast()
        {
            NotificationToast.BeginAnimation(OpacityProperty, null);
            NotificationToast.Opacity = 0;
            if (NotificationToastSlide != null)
            {
                NotificationToastSlide.BeginAnimation(TranslateTransform.YProperty, null);
                NotificationToastSlide.Y = 0;
            }

            NotificationToast.Visibility = Visibility.Collapsed;
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_main == null)
            {
                return;
            }

            // The confirmation card owns the keyboard while it is open: Esc
            // cancels it and global shortcuts wait until it closes.
            if (_main.Dialog.IsOpen)
            {
                if (e.Key == Key.Escape)
                {
                    _main.Dialog.CancelCommand.Execute(null);
                    e.Handled = true;
                }
                else if (Keyboard.Modifiers == ModifierKeys.Control
                    && (e.Key == Key.N || e.Key == Key.OemComma))
                {
                    e.Handled = true;
                }

                return;
            }

            // The install setup card sits directly below the confirmation
            // card. Esc cancels only it, and global shortcuts wait.
            if (_main.IsInstallSetupOpen)
            {
                if (e.Key == Key.Escape)
                {
                    _main.InstallSetup.CancelFromWindow();
                    e.Handled = true;
                }
                else if (Keyboard.Modifiers == ModifierKeys.Control
                    && (e.Key == Key.N || e.Key == Key.OemComma))
                {
                    e.Handled = true;
                }

                return;
            }

            if (e.Key == Key.N && Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (_main.AddMagnetCommand.CanExecute(null))
                {
                    _main.AddMagnetCommand.Execute(null);
                    e.Handled = true;
                }

                return;
            }

            if (e.Key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (_main.OpenSettingsCommand.CanExecute(null))
                {
                    _main.OpenSettingsCommand.Execute(null);
                    e.Handled = true;
                }

                return;
            }

            if (e.Key != Key.Escape)
            {
                return;
            }

            // Escape unwinds the topmost layer only: the magnet dialog, then
            // the settings card. With nothing open it leaves the window alone.
            if (_main.IsTorrentDialogOpen)
            {
                if (_main.TorrentDialog != null && _main.TorrentDialog.CanClose)
                {
                    _main.CloseTorrentDialogCommand.Execute(null);
                }

                e.Handled = true;
                return;
            }

            if (_main.IsSettingsOpen)
            {
                if (_main.CloseSettingsCommand.CanExecute(null))
                {
                    _main.CloseSettingsCommand.Execute(null);
                }

                e.Handled = true;
            }
        }

        private void TorrentDialogScrim_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_main == null || !_main.IsTorrentDialogOpen)
            {
                return;
            }

            if (_main.TorrentDialog != null && _main.TorrentDialog.CanClose)
            {
                _main.CloseTorrentDialogCommand.Execute(null);
            }

            e.Handled = true;
        }

        private void InstallSetupScrim_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_main == null || !_main.IsInstallSetupOpen)
            {
                return;
            }

            _main.InstallSetup.CancelFromWindow();
            e.Handled = true;
        }

        private void DialogScrim_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_main == null || !_main.Dialog.IsOpen)
            {
                return;
            }

            _main.Dialog.CancelCommand.Execute(null);
            e.Handled = true;
        }

        /// <summary>
        /// The settings page fills the workspace below the title bar and slides
        /// in from the right with a soft fade, settling back the same way when
        /// it closes. Reduced-motion users get an instant swap.
        /// </summary>
        private void UpdateSettingsOverlay()
        {
            if (SettingsOverlay == null)
            {
                return;
            }

            var open = _main != null && _main.IsSettingsOpen;
            if (open)
            {
                SettingsOverlay.Visibility = Visibility.Visible;

                if (!HoverMotion.AnimationsEnabled)
                {
                    SettingsPage.BeginAnimation(OpacityProperty, null);
                    SettingsSlide.BeginAnimation(TranslateTransform.XProperty, null);
                    SettingsPage.Opacity = 1;
                    SettingsSlide.X = 0;
                    return;
                }

                var settle = new QuarticEase { EasingMode = EasingMode.EaseOut };
                SettingsPage.BeginAnimation(
                    OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = settle },
                    HandoffBehavior.SnapshotAndReplace);
                SettingsSlide.BeginAnimation(
                    TranslateTransform.XProperty,
                    new DoubleAnimation(26, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = settle },
                    HandoffBehavior.SnapshotAndReplace);
                return;
            }

            if (SettingsOverlay.Visibility != Visibility.Visible)
            {
                return;
            }

            if (!HoverMotion.AnimationsEnabled)
            {
                HideSettingsOverlay();
                return;
            }

            var leave = new CubicEase { EasingMode = EasingMode.EaseIn };
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = leave
            };
            fade.Completed += (sender, args) =>
            {
                if (_main == null || !_main.IsSettingsOpen)
                {
                    HideSettingsOverlay();
                }
            };

            SettingsPage.BeginAnimation(
                OpacityProperty,
                fade,
                HandoffBehavior.SnapshotAndReplace);
            SettingsSlide.BeginAnimation(
                TranslateTransform.XProperty,
                new DoubleAnimation(0, 16, TimeSpan.FromMilliseconds(160)) { EasingFunction = leave },
                HandoffBehavior.SnapshotAndReplace);
        }

        private void HideSettingsOverlay()
        {
            SettingsPage.BeginAnimation(OpacityProperty, null);
            SettingsSlide.BeginAnimation(TranslateTransform.XProperty, null);
            SettingsPage.Opacity = 0;
            SettingsSlide.X = 26;
            SettingsOverlay.Visibility = Visibility.Collapsed;
        }

        /// <summary>
        /// The magnet dialog rises and settles like the settings card, but
        /// sits above it so a newly opened magnet link is never buried.
        /// </summary>
        private void UpdateTorrentDialog()
        {
            if (TorrentDialogOverlay == null)
            {
                return;
            }

            var open = _main != null && _main.IsTorrentDialogOpen;
            if (open)
            {
                TorrentDialogOverlay.Visibility = Visibility.Visible;

                if (!HoverMotion.AnimationsEnabled)
                {
                    TorrentDialogScrim.BeginAnimation(OpacityProperty, null);
                    TorrentDialogCard.BeginAnimation(OpacityProperty, null);
                    TorrentDialogScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    TorrentDialogScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    TorrentDialogLift.BeginAnimation(TranslateTransform.YProperty, null);
                    TorrentDialogScrim.Opacity = 1;
                    TorrentDialogCard.Opacity = 1;
                    TorrentDialogScale.ScaleX = 1;
                    TorrentDialogScale.ScaleY = 1;
                    TorrentDialogLift.Y = 0;
                    return;
                }

                var settle = new QuarticEase { EasingMode = EasingMode.EaseOut };
                TorrentDialogScrim.BeginAnimation(
                    OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    },
                    HandoffBehavior.SnapshotAndReplace);
                TorrentDialogCard.BeginAnimation(
                    OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = settle },
                    HandoffBehavior.SnapshotAndReplace);
                TorrentDialogScale.BeginAnimation(
                    ScaleTransform.ScaleXProperty,
                    new DoubleAnimation(0.965, 1, TimeSpan.FromMilliseconds(300)) { EasingFunction = settle },
                    HandoffBehavior.SnapshotAndReplace);
                TorrentDialogScale.BeginAnimation(
                    ScaleTransform.ScaleYProperty,
                    new DoubleAnimation(0.965, 1, TimeSpan.FromMilliseconds(300)) { EasingFunction = settle },
                    HandoffBehavior.SnapshotAndReplace);
                TorrentDialogLift.BeginAnimation(
                    TranslateTransform.YProperty,
                    new DoubleAnimation(16, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = settle },
                    HandoffBehavior.SnapshotAndReplace);
                return;
            }

            if (TorrentDialogOverlay.Visibility != Visibility.Visible)
            {
                return;
            }

            if (!HoverMotion.AnimationsEnabled)
            {
                HideTorrentDialog();
                return;
            }

            var leave = new CubicEase { EasingMode = EasingMode.EaseIn };
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = leave
            };
            fade.Completed += (sender, args) =>
            {
                if (_main == null || !_main.IsTorrentDialogOpen)
                {
                    HideTorrentDialog();
                }
            };

            TorrentDialogCard.BeginAnimation(
                OpacityProperty,
                fade,
                HandoffBehavior.SnapshotAndReplace);
            TorrentDialogScrim.BeginAnimation(
                OpacityProperty,
                new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(170)) { EasingFunction = leave },
                HandoffBehavior.SnapshotAndReplace);
            TorrentDialogLift.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(0, 10, TimeSpan.FromMilliseconds(160)) { EasingFunction = leave },
                HandoffBehavior.SnapshotAndReplace);
        }

        private void HideTorrentDialog()
        {
            TorrentDialogScrim.BeginAnimation(OpacityProperty, null);
            TorrentDialogCard.BeginAnimation(OpacityProperty, null);
            TorrentDialogScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            TorrentDialogScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            TorrentDialogLift.BeginAnimation(TranslateTransform.YProperty, null);
            TorrentDialogScrim.Opacity = 0;
            TorrentDialogCard.Opacity = 0;
            TorrentDialogScale.ScaleX = 0.965;
            TorrentDialogScale.ScaleY = 0.965;
            TorrentDialogLift.Y = 16;
            TorrentDialogOverlay.Visibility = Visibility.Collapsed;
        }

        private void UpdateInstallSetupOverlay()
        {
            if (InstallSetupOverlay == null)
            {
                return;
            }

            var open = _main != null && _main.InstallSetup != null && _main.InstallSetup.IsOpen;
            if (open)
            {
                InstallSetupOverlay.Visibility = Visibility.Visible;

                if (!HoverMotion.AnimationsEnabled)
                {
                    InstallSetupScrim.BeginAnimation(OpacityProperty, null);
                    InstallSetupCard.BeginAnimation(OpacityProperty, null);
                    InstallSetupScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    InstallSetupScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    InstallSetupLift.BeginAnimation(TranslateTransform.YProperty, null);
                    InstallSetupScrim.Opacity = 1;
                    InstallSetupCard.Opacity = 1;
                    InstallSetupScale.ScaleX = 1;
                    InstallSetupScale.ScaleY = 1;
                    InstallSetupLift.Y = 0;
                    return;
                }

                var settle = new QuarticEase { EasingMode = EasingMode.EaseOut };
                InstallSetupScrim.BeginAnimation(
                    OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    },
                    HandoffBehavior.SnapshotAndReplace);
                InstallSetupCard.BeginAnimation(
                    OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = settle },
                    HandoffBehavior.SnapshotAndReplace);
                InstallSetupScale.BeginAnimation(
                    ScaleTransform.ScaleXProperty,
                    new DoubleAnimation(0.965, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = settle },
                    HandoffBehavior.SnapshotAndReplace);
                InstallSetupScale.BeginAnimation(
                    ScaleTransform.ScaleYProperty,
                    new DoubleAnimation(0.965, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = settle },
                    HandoffBehavior.SnapshotAndReplace);
                InstallSetupLift.BeginAnimation(
                    TranslateTransform.YProperty,
                    new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(280)) { EasingFunction = settle },
                    HandoffBehavior.SnapshotAndReplace);
                return;
            }

            if (InstallSetupOverlay.Visibility != Visibility.Visible)
            {
                return;
            }

            if (!HoverMotion.AnimationsEnabled)
            {
                HideInstallSetupOverlay();
                return;
            }

            var leave = new CubicEase { EasingMode = EasingMode.EaseIn };
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = leave
            };
            fade.Completed += (sender, args) =>
            {
                if (_main == null || _main.InstallSetup == null || !_main.InstallSetup.IsOpen)
                {
                    HideInstallSetupOverlay();
                }
            };

            InstallSetupCard.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
            InstallSetupScrim.BeginAnimation(
                OpacityProperty,
                new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(150)) { EasingFunction = leave },
                HandoffBehavior.SnapshotAndReplace);
            InstallSetupLift.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(0, 10, TimeSpan.FromMilliseconds(140)) { EasingFunction = leave },
                HandoffBehavior.SnapshotAndReplace);
        }

        private void HideInstallSetupOverlay()
        {
            InstallSetupScrim.BeginAnimation(OpacityProperty, null);
            InstallSetupCard.BeginAnimation(OpacityProperty, null);
            InstallSetupScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            InstallSetupScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            InstallSetupLift.BeginAnimation(TranslateTransform.YProperty, null);
            InstallSetupScrim.Opacity = 0;
            InstallSetupCard.Opacity = 0;
            InstallSetupScale.ScaleX = 0.965;
            InstallSetupScale.ScaleY = 0.965;
            InstallSetupLift.Y = 14;
            InstallSetupOverlay.Visibility = Visibility.Collapsed;
        }

        /// <summary>
        /// The confirmation card fades and settles in above every other
        /// layer, and retreats the same way once dismissed.
        /// </summary>
        private void UpdateDialogOverlay()
        {
            if (DialogOverlay == null)
            {
                return;
            }

            var open = _main != null && _main.Dialog != null && _main.Dialog.IsOpen;
            if (open)
            {
                DialogOverlay.Visibility = Visibility.Visible;

                if (!HoverMotion.AnimationsEnabled)
                {
                    DialogScrim.BeginAnimation(OpacityProperty, null);
                    DialogCard.BeginAnimation(OpacityProperty, null);
                    DialogScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    DialogScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    DialogLift.BeginAnimation(TranslateTransform.YProperty, null);
                    DialogScrim.Opacity = 1;
                    DialogCard.Opacity = 1;
                    DialogScale.ScaleX = 1;
                    DialogScale.ScaleY = 1;
                    DialogLift.Y = 0;
                    return;
                }

                var settle = new QuarticEase { EasingMode = EasingMode.EaseOut };
                DialogScrim.BeginAnimation(
                    OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    },
                    HandoffBehavior.SnapshotAndReplace);
                DialogCard.BeginAnimation(
                    OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = settle },
                    HandoffBehavior.SnapshotAndReplace);
                DialogScale.BeginAnimation(
                    ScaleTransform.ScaleXProperty,
                    new DoubleAnimation(0.965, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = settle },
                    HandoffBehavior.SnapshotAndReplace);
                DialogScale.BeginAnimation(
                    ScaleTransform.ScaleYProperty,
                    new DoubleAnimation(0.965, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = settle },
                    HandoffBehavior.SnapshotAndReplace);
                DialogLift.BeginAnimation(
                    TranslateTransform.YProperty,
                    new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(280)) { EasingFunction = settle },
                    HandoffBehavior.SnapshotAndReplace);
                return;
            }

            if (DialogOverlay.Visibility != Visibility.Visible)
            {
                return;
            }

            if (!HoverMotion.AnimationsEnabled)
            {
                HideDialogOverlay();
                return;
            }

            var leave = new CubicEase { EasingMode = EasingMode.EaseIn };
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = leave
            };
            fade.Completed += (sender, args) =>
            {
                if (_main == null || _main.Dialog == null || !_main.Dialog.IsOpen)
                {
                    HideDialogOverlay();
                }
            };

            DialogCard.BeginAnimation(
                OpacityProperty,
                fade,
                HandoffBehavior.SnapshotAndReplace);
            DialogScrim.BeginAnimation(
                OpacityProperty,
                new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(150)) { EasingFunction = leave },
                HandoffBehavior.SnapshotAndReplace);
            DialogLift.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(0, 8, TimeSpan.FromMilliseconds(140)) { EasingFunction = leave },
                HandoffBehavior.SnapshotAndReplace);
        }

        private void HideDialogOverlay()
        {
            DialogScrim.BeginAnimation(OpacityProperty, null);
            DialogCard.BeginAnimation(OpacityProperty, null);
            DialogScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            DialogScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            DialogLift.BeginAnimation(TranslateTransform.YProperty, null);
            DialogScrim.Opacity = 0;
            DialogCard.Opacity = 0;
            DialogScale.ScaleX = 0.965;
            DialogScale.ScaleY = 0.965;
            DialogLift.Y = 12;
            DialogOverlay.Visibility = Visibility.Collapsed;
        }

        private void FitToDesktop()
        {
            // Window dimensions are in device-independent units, while the work
            // area reflects DPI scaling. Keep the shell inside the usable desktop
            // on small laptops and high-DPI displays (including Windows 7).
            var workArea = SystemParameters.WorkArea;
            if (workArea.Width <= 0 || workArea.Height <= 0)
            {
                return;
            }

            MinWidth = Math.Min(MinWidth, Math.Max(860, workArea.Width - 8));
            MinHeight = Math.Min(MinHeight, Math.Max(600, workArea.Height - 8));
            Width = Math.Min(Width, Math.Max(MinWidth, workArea.Width - 32));
            Height = Math.Min(Height, Math.Max(MinHeight, workArea.Height - 32));
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left)
            {
                return;
            }

            if (e.ClickCount == 2)
            {
                ToggleMaximize();
                return;
            }

            // Dragging a maximized title bar restores the window, the same way
            // the system title bar behaves. The restore waits for real motion
            // so the first click of a double-click does not undo the toggle.
            if (_isEmulatedMaximized && WindowState == WindowState.Normal)
            {
                _pendingRestoreDrag = true;
                _dragOrigin = e.GetPosition(this);
                return;
            }

            BeginWindowDrag();
        }

        private void TitleBar_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_pendingRestoreDrag || e.LeftButton != MouseButtonState.Pressed)
            {
                return;
            }

            var position = e.GetPosition(this);
            if (Math.Abs(position.X - _dragOrigin.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(position.Y - _dragOrigin.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            _pendingRestoreDrag = false;
            RestoreFromEmulatedMaximize();
            BeginWindowDrag();
        }

        private void TitleBar_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            _pendingRestoreDrag = false;
        }

        private void BeginWindowDrag()
        {
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // DragMove can fail if the mouse is released between events.
            }
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void MaximizeButton_Click(object sender, RoutedEventArgs e)
        {
            ToggleMaximize();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void ToggleMaximize()
        {
            if (WindowState == WindowState.Maximized)
            {
                // A real OS maximize (double-click, snap, Win+Up) still uses
                // WindowState; hand it back to the system.
                WindowState = WindowState.Normal;
                return;
            }

            if (_isEmulatedMaximized)
            {
                RestoreFromEmulatedMaximize();
                return;
            }

            EmulateMaximize();
        }

        /// <summary>
        /// Snaps the window to the monitor work area in one SetWindowPos call.
        /// Keeping <see cref="WindowState"/> at Normal avoids the DWM
        /// maximize transition, so the layout settles in a single frame.
        /// </summary>
        private void EmulateMaximize()
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero || WindowState != WindowState.Normal)
            {
                WindowState = WindowState.Maximized;
                return;
            }

            NativeRect current;
            if (!GetWindowRect(handle, out current))
            {
                WindowState = WindowState.Maximized;
                return;
            }

            NativeRect work;
            if (!TryGetWorkArea(handle, out work))
            {
                WindowState = WindowState.Maximized;
                return;
            }

            _restoreBounds = current;
            _hasRestoreBounds = true;
            _isEmulatedMaximized = true;

            SetWindowPos(
                handle,
                IntPtr.Zero,
                work.Left,
                work.Top,
                work.Right - work.Left,
                work.Bottom - work.Top,
                SwpNoZOrder | SwpNoActivate);

            ApplyMaximizedChrome();
        }

        private void RestoreFromEmulatedMaximize()
        {
            _isEmulatedMaximized = false;

            var handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero && _hasRestoreBounds)
            {
                SetWindowPos(
                    handle,
                    IntPtr.Zero,
                    _restoreBounds.Left,
                    _restoreBounds.Top,
                    _restoreBounds.Right - _restoreBounds.Left,
                    _restoreBounds.Bottom - _restoreBounds.Top,
                    SwpNoZOrder | SwpNoActivate);
            }
            else if (WindowState == WindowState.Normal)
            {
                // No saved rectangle (for example a very early click): fall
                // back to the dimensions the shell started with.
                FitToDesktop();
            }

            ApplyMaximizedChrome();
        }

        private static bool TryGetWorkArea(IntPtr handle, out NativeRect work)
        {
            work = default(NativeRect);
            var monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);
            var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
            {
                return false;
            }

            work = info.Work;
            return true;
        }

        private void OnWindowBoundsChanged(object sender, EventArgs e)
        {
            // A resize or drag while emulated-maximized means the user has
            // taken manual control of the frame; drop the maximized state so
            // the title bar button matches reality.
            if (!_isEmulatedMaximized || WindowState != WindowState.Normal)
            {
                return;
            }

            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            NativeRect rect;
            NativeRect work;
            if (!GetWindowRect(handle, out rect) || !TryGetWorkArea(handle, out work))
            {
                return;
            }

            if (Math.Abs(rect.Left - work.Left) <= 2
                && Math.Abs(rect.Top - work.Top) <= 2
                && Math.Abs(rect.Right - work.Right) <= 2
                && Math.Abs(rect.Bottom - work.Bottom) <= 2)
            {
                return;
            }

            _isEmulatedMaximized = false;
            ApplyMaximizedChrome();
        }

        private void OnWindowStateChanged(object sender, EventArgs e)
        {
            if (WindowState == WindowState.Maximized)
            {
                // The system owns this frame now; the emulated flag is stale.
                _isEmulatedMaximized = false;
            }

            ApplyMaximizedChrome();
        }

        private void ApplyMaximizedChrome()
        {
            var maximized = _isEmulatedMaximized || WindowState == WindowState.Maximized;

            if (MaximizeIcon != null)
            {
                MaximizeIcon.Visibility = maximized
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            }

            if (RestoreIcon != null)
            {
                RestoreIcon.Visibility = maximized
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (MaximizeButton != null)
            {
                var label = maximized ? "Restore window" : "Maximize window";
                AutomationProperties.SetName(MaximizeButton, label);
                MaximizeButton.ToolTip = maximized ? "Restore" : "Maximize";
            }

            // Rounded silhouettes are a Windows 11 trait. Windows 10 and
            // older keep square corners, and a maximized shell is always
            // square so it sits flush against the desktop edges.
            WindowCorners.Apply(
                this,
                RootShell,
                ShellRoot,
                WindowCorners.DefaultRadius,
                roundedOverride: OsVersionInfo.UseRoundedWindowCorners && !maximized);
        }
    }
}
