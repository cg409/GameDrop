using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace GameDrop.App.Services
{
    public static class RuntimeDependencyKinds
    {
        public const string DirectX = "DirectX";
        public const string VisualCpp = "VisualCpp";
        public const string DotNet = "DotNet";
    }

    public static class RuntimeDependencyStates
    {
        public const string Pending = "pending";
        public const string Installed = "installed";
        public const string Skipped = "skipped";
        public const string Downloading = "downloading";
        public const string Installing = "installing";
        public const string Completed = "completed";
        public const string Failed = "failed";
        public const string Cancelled = "cancelled";
    }

    /// <summary>
    /// One runtime requirement and its live state. Written into the helper
    /// status file and persisted with the downloaded item so the app can show
    /// exactly which runtime was detected, already present, skipped, or
    /// downloaded and installed.
    /// </summary>
    public sealed class RuntimeDependencyStatus
    {
        public string Id { get; set; }
        public string Label { get; set; }
        public string Kind { get; set; }
        public string PackageId { get; set; }
        public string State { get; set; }
        public string Message { get; set; }
        public double? ProgressPercent { get; set; }

        public RuntimeDependencyStatus Clone()
        {
            return new RuntimeDependencyStatus
            {
                Id = Id,
                Label = Label,
                Kind = Kind,
                PackageId = PackageId,
                State = State,
                Message = Message,
                ProgressPercent = ProgressPercent
            };
        }

        public static List<RuntimeDependencyStatus> CloneList(List<RuntimeDependencyStatus> items)
        {
            if (items == null)
            {
                return null;
            }

            var copy = new List<RuntimeDependencyStatus>(items.Count);
            foreach (var item in items)
            {
                if (item != null)
                {
                    copy.Add(item.Clone());
                }
            }

            return copy;
        }
    }

    public sealed class RuntimeDependencyRequirement
    {
        public string Id { get; set; }
        public string Label { get; set; }
        public string Kind { get; set; }
        public string PackageId { get; set; }
        public int MinDotNetRelease { get; set; }
        public bool AllowLegacyDotNet40 { get; set; }
        public string Source { get; set; }
    }

    public sealed class RuntimeDependencyPackage
    {
        public string Id { get; set; }
        public string Kind { get; set; }
        public string Label { get; set; }
        public string Url { get; set; }
        public string FileName { get; set; }
        public string Arguments { get; set; }
        public long ExpectedBytes { get; set; }
        public bool IsDirectX { get; set; }
    }

    public static class RuntimeDependencyCatalog
    {
        public const string DirectX = "directx";
        public const string Vc2005X86 = "vc2005_x86";
        public const string Vc2008X86 = "vc2008_x86";
        public const string Vc2008X64 = "vc2008_x64";
        public const string Vc2010X86 = "vc2010_x86";
        public const string Vc2010X64 = "vc2010_x64";
        public const string Vc2012X86 = "vc2012_x86";
        public const string Vc2012X64 = "vc2012_x64";
        public const string Vc2013X86 = "vc2013_x86";
        public const string Vc2013X64 = "vc2013_x64";
        public const string Vc2015X86 = "vc2015_x86";
        public const string Vc2015X64 = "vc2015_x64";
        public const string Net35 = "net35";
        public const string Net472 = "net472";
        public const string Net48 = "net48";

        private static readonly Dictionary<string, RuntimeDependencyPackage> Packages =
            new Dictionary<string, RuntimeDependencyPackage>(StringComparer.OrdinalIgnoreCase)
            {
                {
                    DirectX,
                    new RuntimeDependencyPackage
                    {
                        Id = DirectX,
                        Kind = RuntimeDependencyKinds.DirectX,
                        Label = "DirectX End-User Runtime (June 2010)",
                        Url = "https://download.microsoft.com/download/8/4/A/84A35BF1-DAFE-4AE8-82AF-AD2AE20B6B14/directx_Jun2010_redist.exe",
                        FileName = "directx_Jun2010_redist.exe",
                        Arguments = "/Q",
                        ExpectedBytes = 95629840,
                        IsDirectX = true
                    }
                },
                {
                    Vc2005X86,
                    Package(Vc2005X86, RuntimeDependencyKinds.VisualCpp, "Visual C++ 2005 x86", "https://download.microsoft.com/download/5/B/C/5BC5DBB3-652D-4DCE-B14A-475AB85EEF6E/vcredist_x86.exe", "vcredist_2005_x86.exe", "/q", 5076456)
                },
                {
                    Vc2008X86,
                    Package(Vc2008X86, RuntimeDependencyKinds.VisualCpp, "Visual C++ 2008 x86", "https://download.microsoft.com/download/5/D/8/5D8C65CB-C849-4025-8E95-C3966CAFD8AE/vcredist_x86.exe", "vcredist_2008_x86.exe", "/q", 4483040)
                },
                {
                    Vc2008X64,
                    Package(Vc2008X64, RuntimeDependencyKinds.VisualCpp, "Visual C++ 2008 x64", "https://download.microsoft.com/download/5/D/8/5D8C65CB-C849-4025-8E95-C3966CAFD8AE/vcredist_x64.exe", "vcredist_2008_x64.exe", "/q", 5211080)
                },
                {
                    Vc2010X86,
                    Package(Vc2010X86, RuntimeDependencyKinds.VisualCpp, "Visual C++ 2010 x86", "https://download.microsoft.com/download/1/6/5/165255E7-1014-4D0A-B094-B6A430A6BFFC/vcredist_x86.exe", "vcredist_2010_x86.exe", "/q", 8993744)
                },
                {
                    Vc2010X64,
                    Package(Vc2010X64, RuntimeDependencyKinds.VisualCpp, "Visual C++ 2010 x64", "https://download.microsoft.com/download/1/6/5/165255E7-1014-4D0A-B094-B6A430A6BFFC/vcredist_x64.exe", "vcredist_2010_x64.exe", "/q", 10277328)
                },
                {
                    Vc2012X86,
                    Package(Vc2012X86, RuntimeDependencyKinds.VisualCpp, "Visual C++ 2012 x86", "https://download.microsoft.com/download/1/6/B/16B06F60-3B20-4FF2-B699-5E9B7962F9AE/VSU_4/vcredist_x86.exe", "vcredist_2012_x86.exe", "/q", 6554576)
                },
                {
                    Vc2012X64,
                    Package(Vc2012X64, RuntimeDependencyKinds.VisualCpp, "Visual C++ 2012 x64", "https://download.microsoft.com/download/1/6/B/16B06F60-3B20-4FF2-B699-5E9B7962F9AE/VSU_4/vcredist_x64.exe", "vcredist_2012_x64.exe", "/q", 7186992)
                },
                {
                    Vc2013X86,
                    Package(Vc2013X86, RuntimeDependencyKinds.VisualCpp, "Visual C++ 2013 x86", "https://aka.ms/highdpimfc2013x86enu", "vcredist_2013_x86.exe", "/install /quiet /norestart", 6510136)
                },
                {
                    Vc2013X64,
                    Package(Vc2013X64, RuntimeDependencyKinds.VisualCpp, "Visual C++ 2013 x64", "https://aka.ms/highdpimfc2013x64enu", "vcredist_2013_x64.exe", "/install /quiet /norestart", 7200744)
                },
                {
                    Vc2015X86,
                    Package(Vc2015X86, RuntimeDependencyKinds.VisualCpp, "Visual C++ 2015-2022 x86", "https://aka.ms/vs/17/release/vc_redist.x86.exe", "vc_redist_2015_2022_x86.exe", "/install /quiet /norestart", 13953392)
                },
                {
                    Vc2015X64,
                    Package(Vc2015X64, RuntimeDependencyKinds.VisualCpp, "Visual C++ 2015-2022 x64", "https://aka.ms/vs/17/release/vc_redist.x64.exe", "vc_redist_2015_2022_x64.exe", "/install /quiet /norestart", 25635768)
                },
                {
                    Net35,
                    Package(Net35, RuntimeDependencyKinds.DotNet, ".NET Framework 3.5", "https://download.microsoft.com/download/2/0/E/20E90413-712F-438C-988E-FDAA79A8AC3D/dotnetfx35.exe", "dotnetfx35.exe", "/q /norestart", 242743296)
                },
                {
                    Net472,
                    Package(Net472, RuntimeDependencyKinds.DotNet, ".NET Framework 4.7.2", "https://go.microsoft.com/fwlink/?LinkId=863265", "NDP472-KB4054530-x86-x64-AllOS-ENU.exe", "/q /norestart", 83970736)
                },
                {
                    Net48,
                    Package(Net48, RuntimeDependencyKinds.DotNet, ".NET Framework 4.8", "https://download.microsoft.com/download/f/3/a/f3a6af84-da23-40a5-8d1c-49cc10c8e76f/NDP48-x86-x64-AllOS-ENU.exe", "NDP48-x86-x64-AllOS-ENU.exe", "/q /norestart", 121346568)
                }
            };

        private static RuntimeDependencyPackage Package(
            string id,
            string kind,
            string label,
            string url,
            string fileName,
            string arguments,
            long bytes)
        {
            return new RuntimeDependencyPackage
            {
                Id = id,
                Kind = kind,
                Label = label,
                Url = url,
                FileName = fileName,
                Arguments = arguments,
                ExpectedBytes = bytes
            };
        }

        public static RuntimeDependencyPackage Find(string packageId)
        {
            if (string.IsNullOrWhiteSpace(packageId))
            {
                return null;
            }

            RuntimeDependencyPackage package;
            return Packages.TryGetValue(packageId.Trim(), out package) ? package : null;
        }

        public static IReadOnlyList<RuntimeDependencyPackage> All
        {
            get { return Packages.Values.ToList(); }
        }
    }

    /// <summary>
    /// Test seams for dependency probing, downloading and running packages.
    /// Production leaves every hook null so the real registry probe, HTTPS
    /// download, signature verification and silent installer run.
    /// </summary>
    public static class DependencyRuntimeHooks
    {
        public static Func<RuntimeDependencyRequirement, bool> IsInstalled { get; set; }
        public static Func<RuntimeDependencyPackage, string, IProgress<double>, CancellationToken, System.Threading.Tasks.Task> Download { get; set; }
        public static Func<RuntimeDependencyPackage, string, Func<bool>, int> RunInstaller { get; set; }
        public static Func<string, string> VerifySignature { get; set; }
        public static Func<string, string, IReadOnlyList<string>> EngineRuntimeProbe { get; set; }

        public static void Reset()
        {
            IsInstalled = null;
            Download = null;
            RunInstaller = null;
            VerifySignature = null;
            EngineRuntimeProbe = null;
        }
    }

    /// <summary>
    /// Finds explicit runtime requirements of an installer. Only versioned or
    /// unmistakable DirectX / Visual C++ / .NET Framework markers count, so a
    /// generic mention such as "directx" or "microsoft" never triggers a
    /// download. When GameDrop's bundled FitGirl engine is available, the
    /// repack's own runtime list is read too.
    /// </summary>
    public sealed class RuntimeDependencyScanner
    {
        private const int MaxInstallerScanBytes = 16 * 1024 * 1024;
        private const int MaxSidecarBytes = 2 * 1024 * 1024;
        private const int MaxFolderDepth = 2;

        private static readonly Regex EngineLinePattern = new Regex(
            @"^\s{2}(?<label>\S.*?)\s{2,}(?<state>installed on this PC|missing.*)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex AnsiPattern = new Regex(
            @"\x1B\[[0-9;]*[A-Za-z]",
            RegexOptions.Compiled);

        private static readonly Regex VcRedistNamePattern = new Regex(
            @"\bvc[_\s-]?redist(?:ributable)?[._\s-]*(?<ver>2005|2008|2010|2012|2013|2015|2017|2019|2022)(?:[._\s-]*(?<arch>x86|x64))?\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex VcCompactPattern = new Regex(
            @"\bvc[_\s-]?(?<ver>2005|2008|2010|2012|2013|2015|2017|2019|2022)[_\s-](?<arch>x86|x64)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex VcVisualPattern = new Regex(
            @"Visual\s+C\+\+[^\r\n]{0,24}?(?<ver>2005|2008|2010|2012|2013|2015|2017|2019|2022)(?:\s*[-\u2013]\s*(?:2015|2017|2019|2022))?[^\r\n]{0,28}?(?:\b(?<arch>x86|x64)\b)?",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex VcRedistLatestNamePattern = new Regex(
            @"\bvc_redist(?:\.(?<arch>x86|x64)(?:\.exe)?|\.exe)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex DirectXPattern = new Regex(
            @"\b(?:directx[._\s-]*(?:jun(?:e)?[._\s-]*2010|9(?:\.0c)?|end[-\s]?user|redist(?:ributable)?|runtime|setup|addon)|dxsetup(?:\.exe)?|dxwebsetup(?:\.exe)?)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex DotNetPattern = new Regex(
            @"(?:\.net\s*(?:framework)?\s*(?<ver>3\.5|4\.0|4\.5(?:\.[12])?|4\.6(?:\.[12])?|4\.7(?:\.[12])?|4\.8)\b|dotnetfx(?<compact>35|40|45|451|452|46|461|462|47|471|472|48)\b|\bndp(?<ndp>35|40|45|451|452|46|461|462|47|471|472|48)\b|\bnetfx(?<netfx>35|40|45|451|452|46|461|462|47|471|472|48)\b)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex DirectXFileNamePattern = new Regex(
            @"^(?:directx.*(?:jun2010|redist)|dxsetup\.exe|dxwebsetup\.exe)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly HashSet<string> SidecarExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".iss", ".ini", ".txt", ".json", ".addon", ".xml", ".cfg", ".bat", ".cmd", ".ps1", ".vbs"
        };

        /// <summary>
        /// Optional hook used for FitGirl repacks: returns the runtime labels
        /// reported by the bundled engine for the repack folder.
        /// </summary>
        public Func<string, IReadOnlyList<string>> EngineRuntimeLabelProvider { get; set; }

        public List<RuntimeDependencyRequirement> Scan(string installerPath, string downloadFolder)
        {
            var found = new List<RuntimeDependencyRequirement>();
            if (string.IsNullOrWhiteSpace(installerPath))
            {
                return found;
            }

            string installerFull;
            try
            {
                installerFull = Path.GetFullPath(installerPath.Trim());
            }
            catch (Exception)
            {
                return found;
            }

            var folder = Path.GetDirectoryName(installerFull);
            if (string.IsNullOrWhiteSpace(folder) && !string.IsNullOrWhiteSpace(downloadFolder))
            {
                folder = downloadFolder.Trim();
            }

            if (File.Exists(installerFull))
            {
                ScanBytes(ReadHead(installerFull, MaxInstallerScanBytes), "installer", found, false, true);
            }

            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
            {
                ScanFolder(folder, installerFull, found);
                if (EngineRuntimeLabelProvider != null && LooksLikeFitGirl(folder, installerFull))
                {
                    try
                    {
                        var labels = EngineRuntimeLabelProvider(folder);
                        if (labels != null)
                        {
                            foreach (var label in labels)
                            {
                                if (!string.IsNullOrWhiteSpace(label))
                                {
                                    AddFromText(label, "FitGirl runtime list", found, true);
                                }
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // The engine report is optional; byte and sidecar scanning still applies.
                    }
                }
            }

            return Deduplicate(found);
        }

        public static string NormalizeLabel(string label)
        {
            if (label == null)
            {
                return string.Empty;
            }

            var text = AnsiPattern.Replace(label, string.Empty).Trim();
            var match = EngineLinePattern.Match("  " + text);
            if (match.Success)
            {
                return match.Groups["label"].Value.Trim();
            }

            return text;
        }

        private static void ScanFolder(string folder, string installerFull, List<RuntimeDependencyRequirement> found)
        {
            var pending = new Stack<KeyValuePair<string, int>>();
            pending.Push(new KeyValuePair<string, int>(folder, 0));
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                var directory = current.Key;
                var depth = current.Value;
                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly);
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (var file in files)
                {
                    if (string.Equals(file, installerFull, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var name = Path.GetFileName(file) ?? string.Empty;
                    var directoryName = Path.GetFileName(Path.GetDirectoryName(file) ?? string.Empty) ?? string.Empty;
                    AddFromFileName(name, directoryName, "folder", found);

                    string extension;
                    try
                    {
                        extension = Path.GetExtension(name);
                    }
                    catch (Exception)
                    {
                        extension = string.Empty;
                    }

                    if (!SidecarExtensions.Contains(extension))
                    {
                        continue;
                    }

                    long length;
                    try
                    {
                        length = new FileInfo(file).Length;
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    if (length <= 0 || length > MaxSidecarBytes)
                    {
                        continue;
                    }

                    try
                    {
                        ScanBytes(File.ReadAllBytes(file), "sidecar " + name, found, false);
                    }
                    catch (Exception)
                    {
                        // Unreadable sidecar files are ignored.
                    }
                }

                if (depth >= MaxFolderDepth)
                {
                    continue;
                }

                IEnumerable<string> directories;
                try
                {
                    directories = Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly);
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (var child in directories)
                {
                    try
                    {
                        var attributes = File.GetAttributes(child);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }

                        var childName = Path.GetFileName(child) ?? string.Empty;
                        AddFromFileName(childName, string.Empty, "folder", found);
                        pending.Push(new KeyValuePair<string, int>(child, depth + 1));
                    }
                    catch (Exception)
                    {
                        // Skip unreadable directories.
                    }
                }
            }
        }

        private static bool LooksLikeFitGirl(string folder, string installerFull)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(file) ?? string.Empty;
                    if (name.StartsWith("fg-", StringComparison.OrdinalIgnoreCase)
                        || name.IndexOf("Verify BIN", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return true;
                    }
                }
            }
            catch (Exception)
            {
                // Fall through to the installer signature check.
            }

            try
            {
                var head = ReadHead(installerFull, 4 * 1024 * 1024);
                if (ContainsText(head, "fitgirl"))
                {
                    return true;
                }
            }
            catch (Exception)
            {
                // Not a FitGirl repack.
            }

            return false;
        }

        private static byte[] ReadHead(string path, int maxBytes)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var length = (int)Math.Min(stream.Length, maxBytes);
                    if (length <= 0)
                    {
                        return new byte[0];
                    }

                    var bytes = new byte[length];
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

                    return bytes;
                }
            }
            catch (Exception)
            {
                return new byte[0];
            }
        }

        private static bool ContainsText(byte[] bytes, string value)
        {
            if (bytes == null || bytes.Length == 0)
            {
                return false;
            }

            var ascii = Encoding.ASCII.GetString(bytes);
            if (ascii.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            var unicode = Encoding.Unicode.GetString(bytes);
            return unicode.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void ScanBytes(byte[] bytes, string source, List<RuntimeDependencyRequirement> found, bool engineLabel, bool structuredBinary = false)
        {
            if (bytes == null || bytes.Length == 0)
            {
                return;
            }

            if (!structuredBinary)
            {
                var ascii = Encoding.GetEncoding(28591).GetString(bytes);
                AddFromText(ascii, source, found, engineLabel);
                if (bytes.Length >= 4)
                {
                    var unicode = Encoding.Unicode.GetString(bytes);
                    AddFromText(unicode, source, found, engineLabel);
                }

                return;
            }

            // Installer executables are binary: only readable string runs are
            // inspected, so random bytes never form a fake "DirectX" or
            // "vcredist" match. Every .NET executable also contains its own
            // target-framework metadata (".NET Framework 4.8" next to
            // ".NETFramework,Version=v4.8"), which is not a game requirement,
            // so that display name is skipped.
            var metadataVersions = ExtractTargetFrameworkVersions(bytes);
            foreach (var line in ExtractPrintableStrings(bytes))
            {
                AddFromTextCore(line, source, found, false, delegate(Match match)
                {
                    if (metadataVersions.Count == 0 || !match.Groups["ver"].Success)
                    {
                        return false;
                    }

                    if (match.Value.IndexOf("Framework", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        return false;
                    }

                    var version = match.Groups["ver"].Value.Replace(".", string.Empty);
                    return metadataVersions.Contains(version);
                });
            }
        }

        private static readonly Regex TargetFrameworkPattern = new Regex(
            @"\.NETFramework,\s*Version=v(?<ver>\d+(?:\.\d+)+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static HashSet<string> ExtractTargetFrameworkVersions(byte[] bytes)
        {
            var versions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                CollectTargetFrameworkVersions(Encoding.GetEncoding(28591).GetString(bytes), versions);
                if (bytes.Length >= 4)
                {
                    CollectTargetFrameworkVersions(Encoding.Unicode.GetString(bytes), versions);
                }
            }
            catch (Exception)
            {
                // Metadata detection is only used to filter self-references.
            }

            return versions;
        }

        private static void CollectTargetFrameworkVersions(string text, HashSet<string> versions)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            foreach (Match match in TargetFrameworkPattern.Matches(text))
            {
                versions.Add(match.Groups["ver"].Value.Replace(".", string.Empty));
            }
        }

        /// <summary>
        /// Extracts readable ASCII and UTF-16LE string runs from a binary.
        /// Runs shorter than four characters are ignored.
        /// </summary>
        private static List<string> ExtractPrintableStrings(byte[] bytes)
        {
            var strings = new List<string>();
            var builder = new StringBuilder(256);
            for (var index = 0; index < bytes.Length; index++)
            {
                var value = bytes[index];
                if (value >= 0x20 && value <= 0x7E)
                {
                    builder.Append((char)value);
                }
                else
                {
                    if (builder.Length >= 4)
                    {
                        strings.Add(builder.ToString());
                    }

                    builder.Length = 0;
                }
            }

            if (builder.Length >= 4)
            {
                strings.Add(builder.ToString());
            }

            builder.Length = 0;
            for (var index = 0; index + 1 < bytes.Length; index++)
            {
                var value = bytes[index];
                if (value >= 0x20 && value <= 0x7E && bytes[index + 1] == 0)
                {
                    builder.Append((char)value);
                    index++;
                }
                else
                {
                    if (builder.Length >= 4)
                    {
                        strings.Add(builder.ToString());
                    }

                    builder.Length = 0;
                }
            }

            if (builder.Length >= 4)
            {
                strings.Add(builder.ToString());
            }

            return strings;
        }

        private static void AddFromFileName(string fileName, string directoryName, string source, List<RuntimeDependencyRequirement> found)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return;
            }

            if (DirectXFileNamePattern.IsMatch(fileName)
                || (string.Equals(directoryName, "directx", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(fileName, "DXSETUP.exe", StringComparison.OrdinalIgnoreCase)))
            {
                AddDirectX(source + ": " + fileName, found);
            }

            if (VcRedistLatestNamePattern.IsMatch(fileName)
                && !VcRedistNamePattern.IsMatch(fileName))
            {
                var match = VcRedistLatestNamePattern.Match(fileName);
                var arch = match.Groups["arch"].Success ? match.Groups["arch"].Value.ToLowerInvariant() : null;
                AddVisualCpp(2015, arch != "x64", arch != "x86", source + ": " + fileName, found);
            }

            AddFromText(fileName, source + ": " + fileName, found, false);
        }

        private static void AddFromText(string text, string source, List<RuntimeDependencyRequirement> found, bool engineLabel)
        {
            AddFromTextCore(text, source, found, engineLabel, null);
        }

        private static void AddFromTextCore(
            string text,
            string source,
            List<RuntimeDependencyRequirement> found,
            bool engineLabel,
            Func<Match, bool> skipDotNetMatch)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            if (engineLabel && string.Equals(text.Trim(), "DirectX", StringComparison.OrdinalIgnoreCase))
            {
                AddDirectX(source, found);
            }

            if (DirectXPattern.IsMatch(text))
            {
                AddDirectX(source, found);
            }

            foreach (Match match in VcRedistNamePattern.Matches(text))
            {
                AddVcMatch(match, text, source, found);
            }

            foreach (Match match in VcCompactPattern.Matches(text))
            {
                AddVcMatch(match, text, source, found);
            }

            foreach (Match match in VcVisualPattern.Matches(text))
            {
                AddVcMatch(match, text, source, found);
            }

            foreach (Match match in VcRedistLatestNamePattern.Matches(text))
            {
                var arch = match.Groups["arch"].Success ? match.Groups["arch"].Value.ToLowerInvariant() : null;
                AddVisualCpp(2015, arch != "x64", arch != "x86", source, found);
            }

            foreach (Match match in DotNetPattern.Matches(text))
            {
                if (skipDotNetMatch != null && skipDotNetMatch(match))
                {
                    continue;
                }

                AddDotNetMatch(match, source, found);
            }
        }

        private static void AddVcMatch(Match match, string text, string source, List<RuntimeDependencyRequirement> found)
        {
            int year;
            if (!int.TryParse(match.Groups["ver"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out year))
            {
                return;
            }

            var archGroup = match.Groups["arch"];
            var arch = archGroup.Success ? archGroup.Value.ToLowerInvariant() : null;
            if (arch == null)
            {
                // Look a short distance after the version for an architecture
                // such as "Visual C++ 2015-2022 Redistributable (x64)".
                var start = match.Index + match.Length;
                var window = text.Substring(start, Math.Min(40, text.Length - start));
                var hasX64 = window.IndexOf("x64", StringComparison.OrdinalIgnoreCase) >= 0
                    || window.IndexOf("64-bit", StringComparison.OrdinalIgnoreCase) >= 0;
                var hasX86 = window.IndexOf("x86", StringComparison.OrdinalIgnoreCase) >= 0
                    || window.IndexOf("32-bit", StringComparison.OrdinalIgnoreCase) >= 0;
                if (hasX64 && !hasX86)
                {
                    arch = "x64";
                }
                else if (hasX86 && !hasX64)
                {
                    arch = "x86";
                }
            }

            AddVisualCpp(year, arch == "x86" || arch == null, arch == "x64" || arch == null, source, found);
        }

        private static void AddVisualCpp(int year, bool includeX86, bool includeX64, string source, List<RuntimeDependencyRequirement> found)
        {
            if (year == 2005)
            {
                includeX64 = false;
                includeX86 = true;
            }

            if (year == 2008 || year == 2010 || year == 2012 || year == 2013)
            {
                if (includeX86)
                {
                    found.Add(VcReq("vc" + year + "_x86", "Visual C++ " + year + " x86", "vc" + year + "_x86", source));
                }

                if (includeX64)
                {
                    found.Add(VcReq("vc" + year + "_x64", "Visual C++ " + year + " x64", "vc" + year + "_x64", source));
                }

                return;
            }

            if (year >= 2015)
            {
                if (includeX86)
                {
                    found.Add(VcReq("vc2015_x86", "Visual C++ 2015-2022 x86", RuntimeDependencyCatalog.Vc2015X86, source));
                }

                if (includeX64)
                {
                    found.Add(VcReq("vc2015_x64", "Visual C++ 2015-2022 x64", RuntimeDependencyCatalog.Vc2015X64, source));
                }
            }
        }

        private static RuntimeDependencyRequirement VcReq(string id, string label, string packageId, string source)
        {
            return new RuntimeDependencyRequirement
            {
                Id = id,
                Label = label,
                Kind = RuntimeDependencyKinds.VisualCpp,
                PackageId = packageId,
                Source = source
            };
        }

        private static void AddDirectX(string source, List<RuntimeDependencyRequirement> found)
        {
            found.Add(new RuntimeDependencyRequirement
            {
                Id = RuntimeDependencyCatalog.DirectX,
                Label = "DirectX",
                Kind = RuntimeDependencyKinds.DirectX,
                PackageId = RuntimeDependencyCatalog.DirectX,
                Source = source
            });
        }

        private static void AddDotNetMatch(Match match, string source, List<RuntimeDependencyRequirement> found)
        {
            var version = match.Groups["ver"].Success ? match.Groups["ver"].Value : null;
            if (string.IsNullOrEmpty(version))
            {
                version = match.Groups["compact"].Success
                    ? match.Groups["compact"].Value
                    : match.Groups["ndp"].Success
                        ? match.Groups["ndp"].Value
                        : match.Groups["netfx"].Success ? match.Groups["netfx"].Value : string.Empty;
            }

            switch (version.Replace(".", string.Empty))
            {
                case "35":
                    AddDotNet("net35", ".NET Framework 3.5", RuntimeDependencyCatalog.Net35, 0, false, source, found);
                    break;
                case "40":
                    AddDotNet("net40", ".NET Framework 4.0", RuntimeDependencyCatalog.Net472, 378389, true, source, found);
                    break;
                case "45":
                    AddDotNet("net45", ".NET Framework 4.5", RuntimeDependencyCatalog.Net472, 378389, false, source, found);
                    break;
                case "451":
                    AddDotNet("net451", ".NET Framework 4.5.1", RuntimeDependencyCatalog.Net472, 378758, false, source, found);
                    break;
                case "452":
                    AddDotNet("net452", ".NET Framework 4.5.2", RuntimeDependencyCatalog.Net472, 379893, false, source, found);
                    break;
                case "46":
                    AddDotNet("net46", ".NET Framework 4.6", RuntimeDependencyCatalog.Net472, 393295, false, source, found);
                    break;
                case "461":
                    AddDotNet("net461", ".NET Framework 4.6.1", RuntimeDependencyCatalog.Net472, 394254, false, source, found);
                    break;
                case "462":
                    AddDotNet("net462", ".NET Framework 4.6.2", RuntimeDependencyCatalog.Net472, 394802, false, source, found);
                    break;
                case "47":
                    AddDotNet("net47", ".NET Framework 4.7", RuntimeDependencyCatalog.Net472, 460798, false, source, found);
                    break;
                case "471":
                    AddDotNet("net471", ".NET Framework 4.7.1", RuntimeDependencyCatalog.Net472, 461308, false, source, found);
                    break;
                case "472":
                    AddDotNet("net472", ".NET Framework 4.7.2", RuntimeDependencyCatalog.Net472, 461808, false, source, found);
                    break;
                case "48":
                    AddDotNet("net48", ".NET Framework 4.8", RuntimeDependencyCatalog.Net48, 528040, false, source, found);
                    break;
            }
        }

        private static void AddDotNet(
            string id,
            string label,
            string packageId,
            int minRelease,
            bool allowLegacy40,
            string source,
            List<RuntimeDependencyRequirement> found)
        {
            found.Add(new RuntimeDependencyRequirement
            {
                Id = id,
                Label = label,
                Kind = RuntimeDependencyKinds.DotNet,
                PackageId = packageId,
                MinDotNetRelease = minRelease,
                AllowLegacyDotNet40 = allowLegacy40,
                Source = source
            });
        }

        private static List<RuntimeDependencyRequirement> Deduplicate(List<RuntimeDependencyRequirement> found)
        {
            var result = new List<RuntimeDependencyRequirement>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in found)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Id) || !seen.Add(item.Id))
                {
                    continue;
                }

                result.Add(item);
            }

            return result;
        }
    }

    /// <summary>
    /// Reads the runtimes a FitGirl repack needs from the bundled engine.
    /// </summary>
    public static class ArcUnpackRuntimeProbe
    {
        private static readonly Regex AnsiPattern = new Regex(
            @"\x1B\[[0-9;]*[A-Za-z]",
            RegexOptions.Compiled);

        public static IReadOnlyList<string> TryReadRuntimeLabels(string enginePath, string repackFolder)
        {
            if (string.IsNullOrWhiteSpace(enginePath) || string.IsNullOrWhiteSpace(repackFolder)
                || !File.Exists(enginePath) || !Directory.Exists(repackFolder))
            {
                return new string[0];
            }

            var hook = DependencyRuntimeHooks.EngineRuntimeProbe;
            if (hook != null)
            {
                try
                {
                    return hook(enginePath, repackFolder) ?? new string[0];
                }
                catch (Exception)
                {
                    return new string[0];
                }
            }

            try
            {
                var startInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = enginePath,
                    Arguments = "runtimes " + EngineHelpers.QuoteArg(repackFolder),
                    WorkingDirectory = Path.GetDirectoryName(enginePath) ?? AppDomain.CurrentDomain.BaseDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                using (var process = new System.Diagnostics.Process { StartInfo = startInfo })
                {
                    process.Start();
                    var outputTask = process.StandardOutput.ReadToEndAsync();
                    var errorTask = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(10000))
                    {
                        try
                        {
                            InstallEngine.TaskKillTree(process.Id, 1500);
                        }
                        catch (Exception)
                        {
                            // Best effort.
                        }

                        return new string[0];
                    }

                    process.WaitForExit(500);
                    var output = outputTask.Wait(1500) ? outputTask.Result : string.Empty;
                    if (string.IsNullOrWhiteSpace(output))
                    {
                        return new string[0];
                    }

                    var labels = new List<string>();
                    using (var reader = new StringReader(output))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            var clean = AnsiPattern.Replace(line, string.Empty);
                            var match = Regex.Match(
                                clean,
                                @"^\s{2}(?<label>\S.*?)\s{2,}(?<state>installed on this PC|missing.*)$",
                                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                            if (match.Success)
                            {
                                labels.Add(match.Groups["label"].Value.Trim());
                            }
                        }
                    }

                    return labels;
                }
            }
            catch (Exception)
            {
                return new string[0];
            }
        }
    }

    public static class RuntimeDependencyPlanner
    {
        public static List<RuntimeDependencyStatus> Plan(
            IEnumerable<RuntimeDependencyRequirement> requirements,
            SystemDependencyProbe probe,
            bool allowVisualCpp,
            bool allowDirectX,
            bool allowRuntimes)
        {
            var result = new List<RuntimeDependencyStatus>();
            if (requirements == null)
            {
                return result;
            }

            probe = probe ?? new SystemDependencyProbe();
            var dotNetAllowed = allowRuntimes || allowVisualCpp || allowDirectX;
            foreach (var requirement in requirements)
            {
                if (requirement == null)
                {
                    continue;
                }

                var package = RuntimeDependencyCatalog.Find(requirement.PackageId);
                var allowed = requirement.Kind == RuntimeDependencyKinds.DirectX
                    ? allowDirectX
                    : requirement.Kind == RuntimeDependencyKinds.VisualCpp
                        ? allowVisualCpp
                        : dotNetAllowed;
                var installed = probe.IsInstalled(requirement);
                var status = new RuntimeDependencyStatus
                {
                    Id = requirement.Id,
                    Label = requirement.Label,
                    Kind = requirement.Kind,
                    PackageId = requirement.PackageId
                };

                if (installed)
                {
                    status.State = RuntimeDependencyStates.Installed;
                    status.Message = "Already installed on this PC.";
                }
                else if (!allowed)
                {
                    status.State = RuntimeDependencyStates.Skipped;
                    status.Message = "Skipped in the install options.";
                }
                else if (package == null)
                {
                    status.State = RuntimeDependencyStates.Failed;
                    status.Message = "No official download is configured for this runtime.";
                }
                else
                {
                    status.State = RuntimeDependencyStates.Pending;
                    status.Message = requirement.Kind == RuntimeDependencyKinds.DotNet
                        && !string.Equals(requirement.Label, package.Label, StringComparison.OrdinalIgnoreCase)
                        ? "Will install " + package.Label + "."
                        : "Will download and install.";
                }

                result.Add(status);
            }

            return result;
        }
    }
}
