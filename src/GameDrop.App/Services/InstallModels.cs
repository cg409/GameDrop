using System;
using System.IO;
using System.Text.RegularExpressions;

namespace GameDrop.App.Services
{
    /// <summary>
    /// Choices collected in the install setup card before a download or
    /// installation starts. Stored with the queue entry and the downloaded
    /// library record so a restart keeps the user's answers.
    /// </summary>
    public sealed class InstallOptions
    {
        public bool AutoInstall { get; set; }
        public string InstallPath { get; set; }
        public bool AllowVisualCpp { get; set; }
        public bool AllowDirectX { get; set; }
        public bool AllowRuntimes { get; set; }
        public bool UacAcknowledged { get; set; }
        public bool LimitMemoryTo2Gb { get; set; }

        public InstallOptions Clone()
        {
            return new InstallOptions
            {
                AutoInstall = AutoInstall,
                InstallPath = InstallPath,
                AllowVisualCpp = AllowVisualCpp,
                AllowDirectX = AllowDirectX,
                AllowRuntimes = AllowRuntimes,
                UacAcknowledged = UacAcknowledged,
                LimitMemoryTo2Gb = LimitMemoryTo2Gb
            };
        }
    }

    /// <summary>
    /// Suggestions and validation for the installation folder. Kept free of
    /// UI types so both the setup card and the installer helper can use it.
    /// </summary>
    public static class InstallPathHelper
    {
        private static readonly Regex RepackTagPattern = new Regex(
            @"\s*[\[\(][^\]\)]*(fitgirl|repack|dodi|multi\d*|update)[^\]\)]*[\]\)]",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RepackWordPattern = new Regex(
            @"\b(fitgirl|repack)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex WhitespacePattern = new Regex(
            @"\s+",
            RegexOptions.Compiled);

        /// <summary>
        /// Builds the default destination: &lt;download drive&gt;\Games\&lt;clean title&gt;.
        /// Example: "Sekiro - Shadows Die Twice [FitGirl Repack]" becomes
        /// "E:\Games\Sekiro - Shadows Die Twice".
        /// </summary>
        public static string BuildDefaultInstallPath(string title, string downloadFolder)
        {
            var root = string.Empty;
            try
            {
                if (!string.IsNullOrWhiteSpace(downloadFolder))
                {
                    root = Path.GetPathRoot(Path.GetFullPath(downloadFolder.Trim()));
                }
            }
            catch (Exception)
            {
                root = string.Empty;
            }

            if (string.IsNullOrWhiteSpace(root))
            {
                try
                {
                    root = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
                }
                catch (Exception)
                {
                    root = string.Empty;
                }
            }

            if (string.IsNullOrWhiteSpace(root))
            {
                root = "C:\\";
            }

            return Path.Combine(root, "Games", CleanTitle(title));
        }

        public static string CleanTitle(string title)
        {
            var value = title ?? string.Empty;
            value = RepackTagPattern.Replace(value, " ");
            value = RepackWordPattern.Replace(value, " ");

            var invalid = Path.GetInvalidFileNameChars();
            var builder = new System.Text.StringBuilder(value.Length);
            foreach (var character in value)
            {
                if (Array.IndexOf(invalid, character) >= 0)
                {
                    builder.Append(' ');
                }
                else
                {
                    builder.Append(character);
                }
            }

            value = WhitespacePattern.Replace(builder.ToString(), " ").Trim(' ', '.', '-', '_');
            if (value.Length > 80)
            {
                value = value.Substring(0, 80).TrimEnd(' ', '.', '-', '_');
            }

            return value.Length == 0 ? "Game" : value;
        }

        /// <summary>
        /// Validates and normalizes an install folder. Returns false with a
        /// user-facing message when the path is unusable.
        /// </summary>
        public static bool TryNormalize(string path, out string normalized, out string error)
        {
            normalized = null;
            error = null;

            if (string.IsNullOrWhiteSpace(path))
            {
                error = "Choose an install folder.";
                return false;
            }

            var trimmed = path.Trim().Trim('"');
            if (trimmed.Length == 0)
            {
                error = "Choose an install folder.";
                return false;
            }

            try
            {
                if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                {
                    error = "That folder path contains characters Windows does not allow.";
                    return false;
                }

                // A few characters are legal in a full path string but not in
                // a folder name; catch them before the installer does. Only
                // the individual segments are checked because the separators
                // between them are of course allowed.
                var invalidNameChars = Path.GetInvalidFileNameChars();
                var withoutRoot = trimmed;
                var root = Path.GetPathRoot(trimmed);
                if (!string.IsNullOrEmpty(root) && trimmed.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    withoutRoot = trimmed.Substring(root.Length);
                }

                var segments = withoutRoot.Split(
                    new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                    StringSplitOptions.RemoveEmptyEntries);
                foreach (var segment in segments)
                {
                    if (segment.IndexOfAny(invalidNameChars) >= 0)
                    {
                        error = "That folder path contains characters Windows does not allow.";
                        return false;
                    }
                }

                if (!Path.IsPathRooted(trimmed))
                {
                    error = "Enter a full folder path such as E:\\Games\\My Game.";
                    return false;
                }

                var full = Path.GetFullPath(trimmed);
                var trimmedFull = full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
                if (string.IsNullOrWhiteSpace(trimmedFull))
                {
                    error = "Choose an install folder.";
                    return false;
                }

                var pathRoot = Path.GetPathRoot(trimmedFull);
                if (!string.IsNullOrEmpty(pathRoot)
                    && string.Equals(
                        trimmedFull.TrimEnd(Path.DirectorySeparatorChar),
                        pathRoot.TrimEnd(Path.DirectorySeparatorChar),
                        StringComparison.OrdinalIgnoreCase))
                {
                    error = "Choose a folder on the drive, not the drive root itself.";
                    return false;
                }

                normalized = trimmedFull;
                return true;
            }
            catch (Exception)
            {
                error = "Enter a valid folder path such as E:\\Games\\My Game.";
                return false;
            }
        }

        public static bool IsSameOrInside(string candidate, string parent)
        {
            if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(parent))
            {
                return false;
            }

            try
            {
                var candidateFull = Path.GetFullPath(candidate.Trim()).TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
                var parentFull = Path.GetFullPath(parent.Trim()).TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
                if (string.Equals(candidateFull, parentFull, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                return candidateFull.StartsWith(
                    parentFull + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
