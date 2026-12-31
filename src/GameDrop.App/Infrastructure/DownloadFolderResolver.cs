using System;
using System.Collections.Generic;
using System.IO;

namespace GameDrop.App.Infrastructure
{
    /// <summary>
    /// Picks the folder a new magnet download starts in.
    ///
    /// A game repack can be tens of gigabytes. Defaulting to the Windows drive
    /// when it is nearly full makes a download fail halfway (or immediately
    /// after the free-space check), so Automatic mode prefers the user's
    /// Downloads folder only when its drive has room; otherwise it uses the
    /// fixed drive with the most free space and puts files in
    /// "GameDrop Downloads" there.
    /// </summary>
    public static class DownloadFolderResolver
    {
        public const long MinimumFreeBytes = 25L * 1024 * 1024 * 1024;
        public const string PreferredFolderName = "GameDrop Downloads";

        public static string Resolve(UserPreferencesService preferences)
        {
            return Resolve(preferences == null ? null : preferences.DefaultDownloadFolder);
        }

        /// <summary>
        /// Returns the explicit custom folder when set, otherwise the smart
        /// automatic destination for this PC right now.
        /// </summary>
        public static string Resolve(string customFolder)
        {
            if (!string.IsNullOrWhiteSpace(customFolder))
            {
                var trimmed = customFolder.Trim();
                try
                {
                    return Path.GetFullPath(trimmed);
                }
                catch
                {
                    return trimmed;
                }
            }

            return ResolveAutomatic();
        }

        public static string ResolveAutomatic()
        {
            var fixedDrives = new List<DriveInfo>();
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (drive.IsReady && drive.DriveType == DriveType.Fixed)
                        {
                            fixedDrives.Add(drive);
                        }
                    }
                    catch
                    {
                        // A drive can disappear between enumeration and probing.
                    }
                }
            }
            catch
            {
                // Drive enumeration is an optimisation; fall back below.
            }

            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var downloads = string.IsNullOrWhiteSpace(profile)
                ? null
                : Path.Combine(profile, "Downloads");
            if (!string.IsNullOrWhiteSpace(downloads)
                && Directory.Exists(downloads)
                && HasFreeSpaceForADownload(downloads, fixedDrives, MinimumFreeBytes))
            {
                return downloads;
            }

            DriveInfo bestDrive = null;
            foreach (var drive in fixedDrives)
            {
                if (bestDrive == null
                    || GetAvailableFreeSpace(drive) > GetAvailableFreeSpace(bestDrive))
                {
                    bestDrive = drive;
                }
            }

            if (bestDrive != null
                && GetAvailableFreeSpace(bestDrive) >= MinimumFreeBytes)
            {
                var preferred = Path.Combine(
                    bestDrive.RootDirectory.FullName,
                    PreferredFolderName);
                try
                {
                    Directory.CreateDirectory(preferred);
                    return preferred;
                }
                catch
                {
                    // The drive root may not be writable; use its Downloads
                    // folder instead if one already exists.
                    var existing = Path.Combine(
                        bestDrive.RootDirectory.FullName,
                        "Downloads");
                    if (Directory.Exists(existing))
                    {
                        return existing;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(downloads))
            {
                return downloads;
            }

            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return string.IsNullOrWhiteSpace(documents) ? profile : documents;
        }

        public static string DescribeMode(UserPreferencesService preferences)
        {
            if (preferences != null && preferences.HasCustomDownloadFolder)
            {
                return "Custom folder";
            }

            return "Automatic";
        }

        private static bool HasFreeSpaceForADownload(
            string path,
            IEnumerable<DriveInfo> drives,
            long minimumFreeBytes)
        {
            try
            {
                var root = Path.GetPathRoot(path);
                foreach (var drive in drives)
                {
                    if (string.Equals(drive.Name, root, StringComparison.OrdinalIgnoreCase))
                    {
                        return GetAvailableFreeSpace(drive) >= minimumFreeBytes;
                    }
                }
            }
            catch
            {
                // An unreadable path does not qualify for the default.
            }

            return false;
        }

        private static long GetAvailableFreeSpace(DriveInfo drive)
        {
            try
            {
                return drive.AvailableFreeSpace;
            }
            catch
            {
                return 0;
            }
        }
    }
}
