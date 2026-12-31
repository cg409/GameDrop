using System;
using System.Collections.Generic;
using System.IO;

namespace GameDrop.App.Services
{
    /// <summary>
    /// Finds the best file to launch inside an installed game folder. The
    /// installer engine does not report an executable path, so the Play
    /// button looks for the most likely game executable (or shortcut): an
    /// .exe/.lnk that is not an uninstaller, redistributable or crash helper,
    /// preferring a shallow file whose name matches the game title.
    /// </summary>
    public static class GameLaunchHelper
    {
        private const int MaxDepth = 4;
        private const int MaxVisitedEntries = 4000;

        private static readonly HashSet<string> IgnoredFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "_CommonRedist",
            "CommonRedist",
            "Redist",
            "Redistributables",
            "DirectX",
            "DotNet",
            "__Installer",
            "$PLUGINSDIR",
            "engine",
            "installer",
            "uninstall"
        };

        private static readonly string[] IgnoredNameFragments =
        {
            "unins",
            "uninstall",
            "setup",
            "installer",
            "vc_redist",
            "vcredist",
            "dxsetup",
            "dxwebsetup",
            "directx",
            "dotnet",
            "oalinst",
            "physx",
            "crashreport",
            "crashhandler",
            "crashpad",
            "bugreporter",
            "werfault",
            "createdump",
            "arc-unpack",
            "gamedrop",
            "easyanticheat",
            "battleye",
            "eac_",
            "beservice",
            "touchup"
        };

        private static readonly HashSet<string> TitleStopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "fitgirl",
            "repack",
            "dodi",
            "game",
            "games",
            "the",
            "and",
            "edition",
            "pc",
            "multi"
        };

        /// <summary>
        /// Returns the full path of the best launch candidate under
        /// <paramref name="installPath"/>, or null when the folder is missing
        /// or contains no launchable executable or shortcut.
        /// </summary>
        public static string FindLaunchTarget(string installPath, string title)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(installPath))
                {
                    return null;
                }

                var root = Path.GetFullPath(installPath.Trim());
                if (!Directory.Exists(root))
                {
                    return null;
                }

                var titleTokens = BuildTitleTokens(title);
                var pending = new Queue<KeyValuePair<string, int>>();
                pending.Enqueue(new KeyValuePair<string, int>(root, 0));
                var visited = 0;

                string bestPath = null;
                var bestScore = int.MinValue;

                while (pending.Count > 0 && visited < MaxVisitedEntries)
                {
                    var current = pending.Dequeue();
                    string[] files;
                    try
                    {
                        files = Directory.GetFiles(current.Key);
                    }
                    catch (Exception)
                    {
                        files = null;
                    }

                    if (files != null)
                    {
                        foreach (var file in files)
                        {
                            visited++;
                            if (visited > MaxVisitedEntries)
                            {
                                break;
                            }

                            var extension = Path.GetExtension(file);
                            var isExe = string.Equals(extension, ".exe", StringComparison.OrdinalIgnoreCase);
                            var isShortcut = string.Equals(extension, ".lnk", StringComparison.OrdinalIgnoreCase);
                            if (!isExe && !isShortcut)
                            {
                                continue;
                            }

                            var name = Path.GetFileNameWithoutExtension(file);
                            if (IsIgnoredName(name))
                            {
                                continue;
                            }

                            // Prefer real executables over shortcuts, shallow
                            // files over deeply nested helpers, and names that
                            // match the game title.
                            var score = isExe ? 1000 : 200;
                            score += (MaxDepth - current.Value) * 25;
                            score += CountTitleMatches(name, titleTokens) * 150;
                            score -= Math.Min(60, file.Length / 8);

                            if (score > bestScore
                                || (score == bestScore
                                    && bestPath != null
                                    && string.CompareOrdinal(file, bestPath) < 0))
                            {
                                bestScore = score;
                                bestPath = file;
                            }
                        }
                    }

                    if (current.Value >= MaxDepth)
                    {
                        continue;
                    }

                    string[] directories;
                    try
                    {
                        directories = Directory.GetDirectories(current.Key);
                    }
                    catch (Exception)
                    {
                        directories = null;
                    }

                    if (directories == null)
                    {
                        continue;
                    }

                    foreach (var directory in directories)
                    {
                        try
                        {
                            var attributes = File.GetAttributes(directory);
                            if ((attributes & FileAttributes.ReparsePoint) != 0)
                            {
                                continue;
                            }
                        }
                        catch (Exception)
                        {
                            continue;
                        }

                        var folderName = Path.GetFileName(directory);
                        if (IgnoredFolderNames.Contains(folderName))
                        {
                            continue;
                        }

                        pending.Enqueue(new KeyValuePair<string, int>(directory, current.Value + 1));
                    }
                }

                return bestPath;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool IsIgnoredName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return true;
            }

            var normalized = name.Trim().ToLowerInvariant();
            foreach (var fragment in IgnoredNameFragments)
            {
                if (normalized.IndexOf(fragment, StringComparison.Ordinal) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static List<string> BuildTitleTokens(string title)
        {
            var tokens = new List<string>();
            if (string.IsNullOrWhiteSpace(title))
            {
                return tokens;
            }

            var cleaned = title;
            try
            {
                cleaned = InstallPathHelper.CleanTitle(title);
            }
            catch (Exception)
            {
                // Use the raw title.
            }

            var builder = new System.Text.StringBuilder();
            foreach (var character in cleaned)
            {
                if (char.IsLetterOrDigit(character))
                {
                    builder.Append(char.ToLowerInvariant(character));
                }
                else if (builder.Length > 0)
                {
                    var token = builder.ToString();
                    builder.Clear();
                    if (token.Length >= 2 && !TitleStopWords.Contains(token) && !tokens.Contains(token))
                    {
                        tokens.Add(token);
                    }
                }
            }

            if (builder.Length > 0)
            {
                var token = builder.ToString();
                if (token.Length >= 2 && !TitleStopWords.Contains(token) && !tokens.Contains(token))
                {
                    tokens.Add(token);
                }
            }

            return tokens;
        }

        private static int CountTitleMatches(string fileName, List<string> titleTokens)
        {
            if (titleTokens == null || titleTokens.Count == 0 || string.IsNullOrWhiteSpace(fileName))
            {
                return 0;
            }

            var builder = new System.Text.StringBuilder();
            foreach (var character in fileName)
            {
                if (char.IsLetterOrDigit(character))
                {
                    builder.Append(char.ToLowerInvariant(character));
                }
            }

            var normalized = builder.ToString();
            if (normalized.Length == 0)
            {
                return 0;
            }

            var matches = 0;
            foreach (var token in titleTokens)
            {
                if (normalized.IndexOf(token, StringComparison.Ordinal) >= 0)
                {
                    matches++;
                }
            }

            return matches;
        }
    }
}
