using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Shell;

namespace GameDrop.App.Infrastructure
{
    /// <summary>
    /// Applies rounded window silhouettes only on Windows 11. On Windows 10,
    /// 8.x and 7 the corners stay square, even if an older release left a
    /// rounded WindowChrome value in XAML.
    /// </summary>
    public static class WindowCorners
    {
        public const double DefaultRadius = 18d;

        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwcpDoNotRound = 1;
        private const int DwmwcpRound = 2;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(
            IntPtr handle,
            int attribute,
            ref int value,
            int valueSize);

        /// <summary>
        /// Static windows (dialogs that are created fresh each time): applies
        /// the corner values now and the DWM preference once the handle exists.
        /// </summary>
        public static void Attach(
            Window window,
            Border root,
            FrameworkElement clipTarget = null,
            double radius = DefaultRadius)
        {
            if (window == null)
            {
                return;
            }

            var rounded = OsVersionInfo.UseRoundedWindowCorners;
            Apply(window, root, clipTarget, radius, rounded);
            window.SourceInitialized += (sender, args) => ApplyDwmPreference(window, rounded);
        }

        /// <summary>
        /// Applies the current state to a window. Safe to call before the
        /// native handle exists; the DWM call is skipped until it does.
        /// </summary>
        public static void Apply(
            Window window,
            Border root,
            FrameworkElement clipTarget = null,
            double radius = DefaultRadius,
            bool? roundedOverride = null)
        {
            if (window == null)
            {
                return;
            }

            var rounded = roundedOverride ?? OsVersionInfo.UseRoundedWindowCorners;
            var effectiveRadius = rounded ? Math.Max(0d, radius) : 0d;

            try
            {
                var chrome = WindowChrome.GetWindowChrome(window);
                if (chrome != null)
                {
                    chrome.CornerRadius = new CornerRadius(effectiveRadius);
                }
            }
            catch (Exception)
            {
                // WindowChrome is optional; the root border still carries the look.
            }

            if (root != null)
            {
                root.CornerRadius = new CornerRadius(effectiveRadius);
            }

            if (clipTarget != null)
            {
                RoundedClip.SetRadius(
                    clipTarget,
                    effectiveRadius > 0d ? Math.Max(0d, effectiveRadius - 1d) : 0d);
            }

            ApplyDwmPreference(window, rounded);
        }

        public static void ApplyDwmPreference(Window window, bool rounded)
        {
            if (window == null)
            {
                return;
            }

            try
            {
                var handle = new WindowInteropHelper(window).Handle;
                if (handle == IntPtr.Zero)
                {
                    return;
                }

                var preference = rounded ? DwmwcpRound : DwmwcpDoNotRound;
                DwmSetWindowAttribute(
                    handle,
                    DwmwaWindowCornerPreference,
                    ref preference,
                    sizeof(int));
            }
            catch (Exception)
            {
                // DWM corner preference is cosmetic; older Windows ignores it.
            }
        }
    }
}
