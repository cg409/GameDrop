using System;
using System.Runtime.InteropServices;

namespace GameDrop.App.Infrastructure
{
    /// <summary>
    /// Real OS version, read from ntdll so the answer does not depend on the
    /// compatibility shims in the application manifest. Windows 11 is build
    /// 22000 and above; everything older keeps square window corners.
    /// </summary>
    public static class OsVersionInfo
    {
        private static readonly Version Current = Detect();

        public static Version Version
        {
            get { return Current; }
        }

        public static bool IsWindows11
        {
            get { return Current.Major >= 10 && Current.Build >= 22000; }
        }

        /// <summary>
        /// True when GameDrop should draw rounded corners. The environment
        /// switch is a QA hook for checking the legacy (square) layout on a
        /// Windows 11 machine; normal users never need to set it.
        /// </summary>
        public static bool UseRoundedWindowCorners
        {
            get { return IsWindows11 && !ForceLegacyCorners; }
        }

        private static bool ForceLegacyCorners
        {
            get
            {
                var value = Environment.GetEnvironmentVariable("GAMEDROP_FORCE_LEGACY_CORNERS");
                return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            }
        }

        private static Version Detect()
        {
            try
            {
                var info = new OsVersionInfoW
                {
                    Size = Marshal.SizeOf(typeof(OsVersionInfoW))
                };
                if (RtlGetVersion(ref info) == 0 && info.MajorVersion > 0)
                {
                    return new Version(
                        Math.Max(0, info.MajorVersion),
                        Math.Max(0, info.MinorVersion),
                        Math.Max(0, info.BuildNumber));
                }
            }
            catch (Exception)
            {
                // Fall through to the managed answer below.
            }

            try
            {
                var version = Environment.OSVersion.Version;
                if (version != null)
                {
                    return version;
                }
            }
            catch (Exception)
            {
                // Use the conservative fallback below.
            }

            return new Version(10, 0, 0);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OsVersionInfoW
        {
            public int Size;
            public int MajorVersion;
            public int MinorVersion;
            public int BuildNumber;
            public int PlatformId;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string ServicePack;
        }

        [DllImport("ntdll.dll", CharSet = CharSet.Unicode)]
        private static extern int RtlGetVersion(ref OsVersionInfoW versionInfo);
    }
}
