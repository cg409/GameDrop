using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Win32;

namespace GameDrop.App.Services
{
    /// <summary>
    /// Reads which DirectX / Visual C++ / .NET Framework runtimes this PC
    /// already has. Registry hives are read once per probe instance so a scan
    /// of several requirements stays fast.
    /// </summary>
    public sealed class SystemDependencyProbe
    {
        private readonly HashSet<string> _vcInstalled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly bool _dotNet35;
        private readonly int _dotNet4Release;
        private readonly string _dotNet4Version;
        private readonly bool _directX;

        public SystemDependencyProbe()
        {
            LoadVisualCpp();
            LoadDotNet(out _dotNet35, out _dotNet4Release, out _dotNet4Version);
            LoadDirectX(out _directX);
        }

        public bool IsInstalled(RuntimeDependencyRequirement requirement)
        {
            if (requirement == null)
            {
                return true;
            }

            var hook = DependencyRuntimeHooks.IsInstalled;
            if (hook != null)
            {
                try
                {
                    return hook(requirement);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            if (requirement.Kind == RuntimeDependencyKinds.DirectX)
            {
                return _directX;
            }

            if (requirement.Kind == RuntimeDependencyKinds.VisualCpp)
            {
                return _vcInstalled.Contains(requirement.PackageId ?? requirement.Id);
            }

            if (requirement.Kind == RuntimeDependencyKinds.DotNet)
            {
                if (string.Equals(requirement.Id, "net35", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(requirement.PackageId, RuntimeDependencyCatalog.Net35, StringComparison.OrdinalIgnoreCase))
                {
                    return _dotNet35;
                }

                if (_dotNet4Release >= requirement.MinDotNetRelease && _dotNet4Release > 0)
                {
                    return true;
                }

                return requirement.AllowLegacyDotNet40
                    && !string.IsNullOrEmpty(_dotNet4Version)
                    && _dotNet4Version.StartsWith("4.0.30319", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private void LoadVisualCpp()
        {
            var versions = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                { "vc2005_x86", new[] { "8.0", "x86" } },
                { "vc2008_x86", new[] { "9.0", "x86" } },
                { "vc2008_x64", new[] { "9.0", "x64" } },
                { "vc2010_x86", new[] { "10.0", "x86" } },
                { "vc2010_x64", new[] { "10.0", "x64" } },
                { "vc2012_x86", new[] { "11.0", "x86" } },
                { "vc2012_x64", new[] { "11.0", "x64" } },
                { "vc2013_x86", new[] { "12.0", "x86" } },
                { "vc2013_x64", new[] { "12.0", "x64" } },
                { "vc2015_x86", new[] { "14.0", "x86" } },
                { "vc2015_x64", new[] { "14.0", "x64" } }
            };

            foreach (var pair in versions)
            {
                var subKey = @"SOFTWARE\Microsoft\VisualStudio\" + pair.Value[0] + @"\VC\Runtimes\" + pair.Value[1];
                if (ReadRuntimeInstalled(RegistryView.Registry64, subKey)
                    || ReadRuntimeInstalled(RegistryView.Registry32, subKey))
                {
                    _vcInstalled.Add(pair.Key);
                }
            }

            var names = new List<string>();
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                    using (var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
                    {
                        if (uninstall == null)
                        {
                            continue;
                        }

                        foreach (var name in uninstall.GetSubKeyNames())
                        {
                            try
                            {
                                using (var item = uninstall.OpenSubKey(name))
                                {
                                    var displayName = item == null ? null : item.GetValue("DisplayName") as string;
                                    if (!string.IsNullOrWhiteSpace(displayName)
                                        && displayName.IndexOf("Visual C++", StringComparison.OrdinalIgnoreCase) >= 0)
                                    {
                                        names.Add(displayName.ToLowerInvariant());
                                    }
                                }
                            }
                            catch (Exception)
                            {
                                // Skip unreadable uninstall entries.
                            }
                        }
                    }
                }
                catch (Exception)
                {
                    // Uninstall inventory is optional.
                }
            }

            foreach (var pair in versions)
            {
                if (_vcInstalled.Contains(pair.Key))
                {
                    continue;
                }

                var year = pair.Key.Substring(2, 4);
                var x64 = pair.Value[1] == "x64";
                foreach (var name in names)
                {
                    if (!MatchesVcName(name, year, x64))
                    {
                        continue;
                    }

                    _vcInstalled.Add(pair.Key);
                    break;
                }
            }
        }

        private static bool MatchesVcName(string lowerName, string year, bool x64)
        {
            var archMatch = x64
                ? lowerName.IndexOf("x64", StringComparison.Ordinal) >= 0
                : lowerName.IndexOf("x86", StringComparison.Ordinal) >= 0;
            if (!archMatch)
            {
                return false;
            }

            if (year == "2015")
            {
                return lowerName.IndexOf("2015", StringComparison.Ordinal) >= 0
                    || lowerName.IndexOf("2017", StringComparison.Ordinal) >= 0
                    || lowerName.IndexOf("2019", StringComparison.Ordinal) >= 0
                    || lowerName.IndexOf("2022", StringComparison.Ordinal) >= 0;
            }

            return lowerName.IndexOf(year, StringComparison.Ordinal) >= 0;
        }

        private static bool ReadRuntimeInstalled(RegistryView view, string subKey)
        {
            try
            {
                using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                using (var key = baseKey.OpenSubKey(subKey))
                {
                    if (key == null)
                    {
                        return false;
                    }

                    var installed = key.GetValue("Installed");
                    if (installed == null)
                    {
                        return false;
                    }

                    try
                    {
                        return Convert.ToInt32(installed, CultureInfo.InvariantCulture) == 1;
                    }
                    catch (Exception)
                    {
                        return false;
                    }
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void LoadDotNet(out bool net35, out int release, out string version)
        {
            net35 = false;
            release = 0;
            version = null;

            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                    {
                        using (var key35 = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v3.5"))
                        {
                            if (key35 != null)
                            {
                                var install = key35.GetValue("Install");
                                if (install != null && Convert.ToInt32(install, CultureInfo.InvariantCulture) == 1)
                                {
                                    net35 = true;
                                }
                            }
                        }

                        using (var full = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full"))
                        {
                            if (full != null)
                            {
                                var releaseValue = full.GetValue("Release");
                                if (releaseValue != null)
                                {
                                    var parsed = Convert.ToInt32(releaseValue, CultureInfo.InvariantCulture);
                                    if (parsed > release)
                                    {
                                        release = parsed;
                                    }
                                }

                                var versionValue = full.GetValue("Version") as string;
                                if (!string.IsNullOrWhiteSpace(versionValue)
                                    && (version == null || string.CompareOrdinal(versionValue, version) > 0))
                                {
                                    version = versionValue.Trim();
                                }
                            }
                        }
                    }
                }
                catch (Exception)
                {
                    // Try the other registry view.
                }
            }
        }

        private static void LoadDirectX(out bool installed)
        {
            installed = false;
            try
            {
                var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
                var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                var system32 = string.IsNullOrWhiteSpace(system) ? Path.Combine(windows, "System32") : system;
                var syswow64 = Path.Combine(windows, "SysWOW64");
                var systemHas = File.Exists(Path.Combine(system32, "d3dx9_43.dll"));
                if (Environment.Is64BitOperatingSystem)
                {
                    var wowHas = File.Exists(Path.Combine(syswow64, "d3dx9_43.dll"));
                    installed = systemHas && wowHas;
                }
                else
                {
                    installed = systemHas;
                }
            }
            catch (Exception)
            {
                installed = false;
            }
        }
    }
}
