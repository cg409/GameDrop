using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace GameDrop.App.Services
{
    /// <summary>
    /// What GameDrop found inside a finished download folder: the installer
    /// to run, whether it is a FitGirl repack or another Inno Setup package,
    /// and whether unattended installation is supported.
    /// </summary>
    public sealed class InstallerDetection
    {
        public string InstallerPath { get; set; }
        public string InstallerKind { get; set; }
        public bool SilentSupported { get; set; }
        public bool IsFitGirl { get; set; }
        public bool ModernComponents { get; set; }
    }

    /// <summary>
    /// Finds the installer inside a completed download. Only a few well-known
    /// patterns are recognized so unrelated self-extractors are not started
    /// unattended by accident.
    /// </summary>
    public static class GameInstallerDetector
    {
        private const int SignatureBytes = 12 * 1024 * 1024;

        private static readonly Regex ExcludedNamePattern = new Regex(
            @"^(unins|uninstall|vcredist|vc_redist|redist|dxsetup|dxwebsetup|dotnet|physx|oalinst|directx|setup\.tmp)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex FitGirlFolderPattern = new Regex(
            @"(^|[\\/_\-\s])fitgirl([\\/_\-\s]|$)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly string[] ExcludedFolderNames =
        {
            "redist", "_redist", "commonredist", "_commonredist", "directx", "vcredist", "dotnet"
        };

        public static bool IsFitGirlTitle(string title)
        {
            return !string.IsNullOrWhiteSpace(title)
                && title.IndexOf("fitgirl", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Best-effort FitGirl hint from the torrent preview before any file
        /// has been downloaded: the title or selected file names may reveal
        /// the repack's fg-*.bin data files.
        /// </summary>
        public static bool IsFitGirlPreview(string title, IEnumerable<string> selectedPaths)
        {
            if (IsFitGirlTitle(title))
            {
                return true;
            }

            if (selectedPaths == null)
            {
                return false;
            }

            foreach (var path in selectedPaths)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                var name = Path.GetFileName(path.Replace('/', Path.DirectorySeparatorChar)) ?? string.Empty;
                if (name.IndexOf("fitgirl", StringComparison.OrdinalIgnoreCase) >= 0
                    || (name.StartsWith("fg-", StringComparison.OrdinalIgnoreCase)
                        && name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                    || name.StartsWith("fg-selective-", StringComparison.OrdinalIgnoreCase)
                    || name.IndexOf("Verify BIN", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        public static InstallerDetection Detect(
            string title,
            string savePath,
            IEnumerable<string> selectedPaths)
        {
            var result = new InstallerDetection
            {
                InstallerKind = InstallerKinds.None,
                IsFitGirl = IsFitGirlTitle(title)
            };

            if (string.IsNullOrWhiteSpace(savePath))
            {
                return result;
            }

            string root;
            try
            {
                root = Path.GetFullPath(savePath.Trim());
            }
            catch (Exception)
            {
                return result;
            }

            if (!Directory.Exists(root))
            {
                return result;
            }

            if (!result.IsFitGirl)
            {
                result.IsFitGirl = FitGirlFolderPattern.IsMatch(Path.GetFileName(root.TrimEnd('\\', '/')) ?? string.Empty);
            }

            var candidates = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (selectedPaths != null)
            {
                foreach (var relative in selectedPaths)
                {
                    if (string.IsNullOrWhiteSpace(relative))
                    {
                        continue;
                    }

                    var normalized = relative.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                    if (!normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var full = Path.Combine(root, normalized);
                    if (IsUsableCandidate(full, root) && seen.Add(full))
                    {
                        candidates.Add(full);
                    }
                }
            }

            try
            {
                CollectDiskCandidates(root, root, 0, candidates, seen);
            }
            catch (Exception)
            {
                // A partial disk scan still leaves the selected-file candidates.
            }

            if (candidates.Count == 0)
            {
                return result;
            }

            if (!result.IsFitGirl)
            {
                result.IsFitGirl = HasFitGirlDataFiles(root);
            }

            string bestPath = null;
            var bestScore = int.MinValue;
            var bestBytes = false;
            var bestInno = false;
            var bestFitGirl = false;
            var bestModern = false;

            foreach (var candidate in candidates)
            {
                var inno = false;
                var fitGirl = false;
                var modern = false;
                var hasBytes = TryInspect(candidate, out inno, out fitGirl, out modern);

                var score = 0;
                var fileName = Path.GetFileName(candidate) ?? string.Empty;
                if (string.Equals(fileName, "setup.exe", StringComparison.OrdinalIgnoreCase))
                {
                    score += 60;
                }
                else if (fileName.IndexOf("setup", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    score += 20;
                }
                else if (fileName.IndexOf("install", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    score += 10;
                }

                GetRelativeDepth(root, candidate, out var depth);
                score -= depth * 6;

                if (inno) score += 45;
                if (fitGirl) score += 45;
                if (result.IsFitGirl && string.Equals(fileName, "setup.exe", StringComparison.OrdinalIgnoreCase)) score += 25;
                if (!hasBytes) score -= 10;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestPath = candidate;
                    bestBytes = hasBytes;
                    bestInno = inno;
                    bestFitGirl = fitGirl;
                    bestModern = modern;
                }
            }

            result.InstallerPath = bestPath;
            var isFitGirl = result.IsFitGirl || bestFitGirl;

            if (isFitGirl)
            {
                result.InstallerKind = InstallerKinds.FitGirl;
                result.IsFitGirl = true;
            }
            else if (bestInno)
            {
                result.InstallerKind = InstallerKinds.Inno;
            }
            else
            {
                result.InstallerKind = InstallerKinds.Generic;
            }

            result.ModernComponents = isFitGirl && bestModern;
            result.SilentSupported = isFitGirl || bestInno;
            return result;
        }

        public static void ApplyToRecord(DownloadedItemRecord record, InstallerDetection detection)
        {
            if (record == null)
            {
                return;
            }

            record.InstallerPath = detection == null ? null : detection.InstallerPath;
            record.InstallerKind = detection == null || string.IsNullOrWhiteSpace(detection.InstallerKind)
                ? InstallerKinds.None
                : detection.InstallerKind;
            record.SilentSupported = detection != null && detection.SilentSupported;
            record.IsFitGirl = detection != null && detection.IsFitGirl;
            record.ModernComponents = detection != null && detection.ModernComponents;
        }

        private static bool IsUsableCandidate(string fullPath, string root)
        {
            if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
            {
                return false;
            }

            if (!IsInside(root, fullPath))
            {
                return false;
            }

            var name = Path.GetFileName(fullPath) ?? string.Empty;
            if (ExcludedNamePattern.IsMatch(name))
            {
                return false;
            }

            var directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
            var relativeDirectory = directory.Length > root.Length
                ? directory.Substring(root.Length).Trim(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : string.Empty;
            if (relativeDirectory.Length > 0)
            {
                var segments = relativeDirectory.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var segment in segments)
                {
                    if (ExcludedFolderNames.Any(excluded => string.Equals(excluded, segment, StringComparison.OrdinalIgnoreCase)))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private static bool IsInside(string root, string path)
        {
            try
            {
                var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                var normalizedPath = Path.GetFullPath(path);
                return normalizedPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void CollectDiskCandidates(string root, string directory, int depth, List<string> candidates, HashSet<string> seen)
        {
            if (depth > 2)
            {
                return;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(directory, "*.exe", SearchOption.TopDirectoryOnly);
            }
            catch (Exception)
            {
                return;
            }

            foreach (var file in files)
            {
                if (IsUsableCandidate(file, root) && seen.Add(file))
                {
                    candidates.Add(file);
                }
            }

            if (depth == 2)
            {
                return;
            }

            IEnumerable<string> subdirectories;
            try
            {
                subdirectories = Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly);
            }
            catch (Exception)
            {
                return;
            }

            foreach (var subdirectory in subdirectories)
            {
                var name = Path.GetFileName(subdirectory) ?? string.Empty;
                if (ExcludedFolderNames.Any(excluded => string.Equals(excluded, name, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                CollectDiskCandidates(root, subdirectory, depth + 1, candidates, seen);
            }
        }

        private static void GetRelativeDepth(string root, string path, out int depth)
        {
            depth = 0;
            try
            {
                var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? string.Empty;
                if (directory.Length <= normalizedRoot.Length)
                {
                    return;
                }

                var relative = directory.Substring(normalizedRoot.Length).Trim(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (relative.Length == 0)
                {
                    return;
                }

                depth = relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries).Length;
            }
            catch (Exception)
            {
                depth = 0;
            }
        }

        private static bool HasFitGirlDataFiles(string root)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(file) ?? string.Empty;
                    if (name.StartsWith("fg-", StringComparison.OrdinalIgnoreCase)
                        && (name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)
                            || name.IndexOf("selective", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        return true;
                    }

                    if (name.IndexOf("Verify BIN", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return true;
                    }
                }
            }
            catch (Exception)
            {
                return false;
            }

            return false;
        }

        private static bool TryInspect(string path, out bool inno, out bool fitGirl, out bool modern)
        {
            inno = false;
            fitGirl = false;
            modern = false;

            byte[] bytes;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var length = (int)Math.Min(stream.Length, SignatureBytes);
                    if (length <= 0)
                    {
                        return false;
                    }

                    bytes = new byte[length];
                    var read = 0;
                    while (read < length)
                    {
                        var count = stream.Read(bytes, read, length - read);
                        if (count <= 0)
                        {
                            break;
                        }

                        read += count;
                    }

                    if (read < length)
                    {
                        Array.Resize(ref bytes, read);
                    }
                }
            }
            catch (Exception)
            {
                return false;
            }

            if (bytes.Length == 0)
            {
                return false;
            }

            var ascii = Encoding.ASCII.GetString(bytes);
            var unicode = Encoding.Unicode.GetString(bytes);
            var hasDirectX = Contains(ascii, unicode, "directx");
            var hasMicrosoft = Contains(ascii, unicode, "microsoft");
            inno = Contains(ascii, unicode, "Inno Setup");
            fitGirl = Contains(ascii, unicode, "fitgirl");
            modern = hasDirectX && hasMicrosoft;
            return true;
        }

        private static bool Contains(string ascii, string unicode, string value)
        {
            return ascii.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0
                || unicode.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
