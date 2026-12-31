using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace GameDrop.App.Infrastructure
{
    /// <summary>
    /// Creates and removes the per-user desktop shortcut (GameDrop.lnk) using
    /// the Windows shell link COM interfaces, so it does not depend on Windows
    /// Script Host. The desktop folder can be redirected with the
    /// GAMEDROP_DESKTOP_DIR environment variable for tests and automation.
    /// </summary>
    public static class DesktopShortcutService
    {
        public const string FileName = "GameDrop.lnk";
        public const string DesktopOverrideVariable = "GAMEDROP_DESKTOP_DIR";
        public const string ShortcutDescription = "GameDrop - magnet and direct downloader for Windows";

        /// <summary>
        /// Folder that holds the user's desktop shortcuts. Uses
        /// GAMEDROP_DESKTOP_DIR when it is set, otherwise the real Desktop.
        /// </summary>
        public static string GetDesktopDirectory()
        {
            var overrideDirectory = Environment.GetEnvironmentVariable(DesktopOverrideVariable);
            if (!string.IsNullOrWhiteSpace(overrideDirectory))
            {
                return Path.GetFullPath(overrideDirectory.Trim());
            }

            return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        }

        public static string GetShortcutPath()
        {
            return Path.Combine(GetDesktopDirectory(), FileName);
        }

        public static bool Exists()
        {
            return ExistsIn(GetDesktopDirectory());
        }

        public static bool ExistsIn(string desktopDirectory)
        {
            if (string.IsNullOrWhiteSpace(desktopDirectory))
            {
                return false;
            }

            try
            {
                return File.Exists(Path.Combine(desktopDirectory, FileName));
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Full path of the running GameDrop.exe, which is the shortcut target.
        /// </summary>
        public static string GetTargetPath()
        {
            try
            {
                var path = Process.GetCurrentProcess().MainModule.FileName;
                if (!string.IsNullOrWhiteSpace(path))
                {
                    return Path.GetFullPath(path);
                }
            }
            catch
            {
                // Fall back to the folder next to the running executable.
            }

            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "GameDrop.exe");
        }

        /// <summary>
        /// Creates the desktop shortcut for the running GameDrop.exe. Returns
        /// false and sets <paramref name="error"/> when the shortcut cannot be
        /// written.
        /// </summary>
        public static bool TryCreate(out string error)
        {
            return TryCreate(GetDesktopDirectory(), GetTargetPath(), out error);
        }

        public static bool TryCreate(string desktopDirectory, out string error)
        {
            return TryCreate(desktopDirectory, GetTargetPath(), out error);
        }

        public static bool TryCreate(string desktopDirectory, string targetPath, out string error)
        {
            error = null;
            try
            {
                if (string.IsNullOrWhiteSpace(desktopDirectory))
                {
                    error = "The desktop folder is not available.";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(targetPath))
                {
                    error = "The GameDrop executable path is not available.";
                    return false;
                }

                var target = Path.GetFullPath(targetPath);
                if (!File.Exists(target))
                {
                    error = "GameDrop.exe was not found at " + target + ".";
                    return false;
                }

                var folder = Path.GetFullPath(desktopDirectory);
                Directory.CreateDirectory(folder);
                var shortcutPath = Path.Combine(folder, FileName);

                var link = (IShellLinkW)new ShellLink();
                try
                {
                    link.SetPath(target);
                    link.SetArguments(string.Empty);
                    link.SetWorkingDirectory(Path.GetDirectoryName(target) ?? folder);
                    link.SetDescription(ShortcutDescription);
                    link.SetIconLocation(target, 0);
                    ((IPersistFile)link).Save(shortcutPath, true);
                }
                finally
                {
                    Marshal.FinalReleaseComObject(link);
                }

                return true;
            }
            catch (Exception exception)
            {
                error = exception.Message;
                return false;
            }
        }

        /// <summary>
        /// Deletes GameDrop.lnk from the desktop. Other desktop shortcuts are
        /// never touched, and a missing GameDrop.lnk counts as success.
        /// </summary>
        public static bool TryDelete(out string error)
        {
            return TryDelete(GetDesktopDirectory(), out error);
        }

        public static bool TryDelete(string desktopDirectory, out string error)
        {
            error = null;
            try
            {
                if (string.IsNullOrWhiteSpace(desktopDirectory))
                {
                    error = "The desktop folder is not available.";
                    return false;
                }

                var shortcutPath = Path.Combine(desktopDirectory, FileName);
                if (File.Exists(shortcutPath))
                {
                    File.Delete(shortcutPath);
                }

                return true;
            }
            catch (Exception exception)
            {
                error = exception.Message;
                return false;
            }
        }

        /// <summary>
        /// First-run helper: creates the shortcut only when it is missing, so
        /// an installer-created or user-edited shortcut is left alone. Returns
        /// true when a new shortcut was written.
        /// </summary>
        public static bool EnsureCreated(IAppLogger logger)
        {
            if (Exists())
            {
                return false;
            }

            string error;
            if (TryCreate(out error))
            {
                logger?.Info("App", "Desktop shortcut created at " + GetShortcutPath() + ".");
                return true;
            }

            logger?.Warn("App", "The desktop shortcut could not be created: " + error);
            return false;
        }

        [ComImport]
        [Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLink
        {
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("000214F9-0000-0000-C000-000000000046")]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);

            void GetIDList(out IntPtr ppidl);

            void SetIDList(IntPtr pidl);

            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);

            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);

            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);

            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);

            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);

            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);

            void GetHotkey(out ushort pwHotkey);

            void SetHotkey(ushort wHotkey);

            void GetShowCmd(out int piShowCmd);

            void SetShowCmd(int iShowCmd);

            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);

            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);

            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);

            void Resolve(IntPtr hwnd, uint fFlags);

            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("0000010b-0000-0000-C000-000000000046")]
        private interface IPersistFile
        {
            void GetClassID(out Guid pClassID);

            [PreserveSig]
            int IsDirty();

            void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);

            void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);

            void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);

            void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
        }
    }
}
