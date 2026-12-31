using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using GameDrop.App.Infrastructure;
using Microsoft.Win32;

namespace GameDrop.App.Services
{
    /// <summary>
    /// Result of writing or clearing a per-user association choice.
    /// </summary>
    public sealed class UserChoiceWriteResult
    {
        public bool Succeeded { get; set; }
        public bool Changed { get; set; }
        public string Error { get; set; }
    }

    /// <summary>
    /// Per-user Windows 10/11 default-app writer for a URL protocol.
    ///
    /// Windows 11 24H2/25H2 reads <c>UserChoiceLatest</c> (a salted hash keyed to
    /// the ProgId subkey's last-write time) once the per-user AppDefaults
    /// HashVersion flag is set, and otherwise falls back to the classic
    /// <c>UserChoice</c> hash. Both keys are written when the machine supports
    /// the new scheme so a magnet: click resolves to the registered ProgId
    /// without opening the Windows Settings app.
    ///
    /// The UserChoiceLatest token encoder, lookup tables and mixing routines are
    /// adapted from cssxn/UserChoiceLatestHash (MIT License):
    ///
    ///   Copyright (c) 2026 cssxn
    ///
    ///   Permission is hereby granted, free of charge, to any person obtaining a
    ///   copy of this software and associated documentation files (the
    ///   "Software"), to deal in the Software without restriction, including
    ///   without limitation the rights to use, copy, modify, merge, publish,
    ///   distribute, sublicense, and/or sell copies of the Software, and to
    ///   permit persons to whom the Software is furnished to do so, subject to
    ///   the following conditions:
    ///
    ///   The above copyright notice and this permission notice shall be included
    ///   in all copies or substantial portions of the Software.
    ///
    ///   THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS
    ///   OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
    ///   MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.
    ///   IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY
    ///   CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT,
    ///   TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE
    ///   SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
    ///
    /// Legacy UserChoice hash layout follows the public PS-SFTA algorithm
    /// (https://github.com/DanysysTeam/PS-SFTA, MIT License).
    /// </summary>
    public static class UserChoiceAssociation
    {
        public const string UrlAssociationsRoot =
            @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations";

        private const string FileExtsRoot =
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts";

        private const string ToastsPath =
            @"Software\Microsoft\Windows\CurrentVersion\ApplicationAssociationToasts";

        private const int SupportedSchemeVersion = 1;
        private const int ErrorFileNotFound = 2;
        private const int KeyQueryValue = 0x0001;
        private const int KeySetValue = 0x0002;
        private const int KeyAllAccess = 0x20019;

        private static readonly UIntPtr Hkcu = new UIntPtr(0x80000001UL);

        // Field order inside the canonical UserChoiceLatest input for machine
        // classes 0, 1 and 2. Fields: 0 assoc, 1 sid, 2 progid, 3 timestampHex,
        // 4 salt, 5 machineId. The salt -> class mapping is fixed by Windows.
        private static readonly int[][] FieldOrders =
        {
            new[] { 4, 0, 3, 5, 2, 1 },
            new[] { 4, 3, 0, 1, 5, 2 },
            new[] { 1, 3, 4, 0, 5, 2 }
        };

        private static readonly string[] SaltGuids =
        {
            "{3822B7CA-C2F4-4889-B8CC-4CE39A8FB81C}",
            "{D185E0A1-E265-4724-AA21-3A17B038D72E}",
            "{97B6BCF4-C367-4577-95BE-73BD3053A5E0}"
        };

        private static readonly object SaltSync = new object();
        private static readonly Dictionary<int, string> SaltCache = new Dictionary<int, string>();
        private static string _legacyUserExperience;

        /// <summary>
        /// The ProgId the current user's magnet choice resolves to, preferring
        /// UserChoiceLatest over the legacy UserChoice key. Null when unset.
        /// </summary>
        public static string GetSelectedProgId(string protocol)
        {
            if (string.IsNullOrWhiteSpace(protocol))
            {
                return null;
            }

            var associationPath = UrlAssociationsRoot + "\\" + protocol;
            var latest = ReadValue(associationPath + @"\UserChoiceLatest\ProgId", "ProgId");
            if (!string.IsNullOrWhiteSpace(latest))
            {
                return latest;
            }

            return ReadValue(associationPath + @"\UserChoice", "ProgId");
        }

        public static bool OwnsProtocol(string protocol, string progId)
        {
            return string.Equals(
                GetSelectedProgId(protocol),
                progId,
                StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Makes <paramref name="progId"/> the current user's default for
        /// <paramref name="protocol"/> by writing UserChoiceLatest (when this
        /// Windows build uses it) and the legacy UserChoice key. Idempotent:
        /// an already valid choice is left untouched so its timestamps and
        /// hashes stay stable across launches.
        /// </summary>
        public static UserChoiceWriteResult SetDefault(
            string protocol,
            string progId,
            IAppLogger logger = null)
        {
            var result = new UserChoiceWriteResult();
            try
            {
                if (string.IsNullOrWhiteSpace(protocol) || string.IsNullOrWhiteSpace(progId))
                {
                    return Fail(result, "A protocol and ProgId are required.");
                }

                var sid = GetUserSid();
                if (string.IsNullOrWhiteSpace(sid))
                {
                    return Fail(result, "The current user SID could not be read.");
                }

                var scheme = GetHashSchemeVersion(sid);
                if (scheme > SupportedSchemeVersion)
                {
                    return Fail(
                        result,
                        "Windows uses a newer UserChoiceLatest hash scheme (version " + scheme
                        + "); update GameDrop before changing magnet links.");
                }

                string machineId = null;
                string salt = null;
                var machineClass = 0;
                string machineReason = null;
                try
                {
                    machineId = GetMachineId();
                    if (string.IsNullOrWhiteSpace(machineId))
                    {
                        machineReason = "SQMClient MachineId was not found";
                    }
                    else
                    {
                        machineClass = GetMachineClass(machineId);
                        salt = GetSaltForClass(machineClass);
                    }
                }
                catch (Exception exception)
                {
                    machineReason = exception.Message;
                }

                var writeLatest = !string.IsNullOrWhiteSpace(machineId) && !string.IsNullOrWhiteSpace(salt);
                if (!writeLatest && scheme >= 1)
                {
                    return Fail(
                        result,
                        "Windows requires a UserChoiceLatest hash here, but its machine salt could not be read ("
                        + (machineReason ?? "unknown reason") + ").");
                }

                if (writeLatest)
                {
                    var canary = CheckExistingHashes(protocol, sid, machineId, machineClass, salt);
                    if (canary == CanaryResult.Mismatch)
                    {
                        return Fail(
                            result,
                            "Windows is using a UserChoiceLatest hash this GameDrop build does not recognize. Nothing was changed.");
                    }
                }

                var changed = false;
                if (writeLatest)
                {
                    try
                    {
                        changed |= WriteLatest(protocol, progId, sid, machineId, machineClass, salt);
                    }
                    catch (UnauthorizedAccessException exception)
                    {
                        TryRemoveChoiceKeys(protocol, progId);
                        return Fail(
                            result,
                            "Windows denied the UserChoiceLatest write (" + exception.Message + ").");
                    }
                    catch (SecurityException exception)
                    {
                        TryRemoveChoiceKeys(protocol, progId);
                        return Fail(
                            result,
                            "Windows denied the UserChoiceLatest write (" + exception.Message + ").");
                    }
                }

                try
                {
                    changed |= WriteLegacy(protocol, progId, sid);
                }
                catch (Exception exception)
                {
                    if (writeLatest && scheme >= 1)
                    {
                        // UserChoiceLatest is authoritative on this build; a
                        // refused legacy fallback does not change the default.
                        logger?.Warn(
                            "Downloads",
                            "The fallback UserChoice key could not be written; UserChoiceLatest is already in place.",
                            exception);
                    }
                    else
                    {
                        if (writeLatest)
                        {
                            TryRemoveChoiceKeys(protocol, progId);
                        }

                        return Fail(
                            result,
                            "Windows denied the UserChoice write (" + exception.Message + ").");
                    }
                }

                changed |= SetToast(progId, protocol);
                result.Succeeded = true;
                result.Changed = changed;
                return result;
            }
            catch (Exception exception)
            {
                TryRemoveChoiceKeys(protocol, progId);
                return Fail(result, exception.Message);
            }
        }

        /// <summary>
        /// Clears the protocol's UserChoiceLatest and UserChoice keys only when
        /// they point at <paramref name="progId"/>, and removes the GameDrop
        /// toast value. A choice owned by another app is never touched.
        /// </summary>
        public static UserChoiceWriteResult ClearDefault(string protocol, string progId)
        {
            var result = new UserChoiceWriteResult();
            try
            {
                if (string.IsNullOrWhiteSpace(protocol) || string.IsNullOrWhiteSpace(progId))
                {
                    return Fail(result, "A protocol and ProgId are required.");
                }

                var changed = ClearProtocolChoice(protocol, progId);
                result.Succeeded = true;
                result.Changed = changed;
                return result;
            }
            catch (Exception exception)
            {
                return Fail(result, exception.Message);
            }
        }

        private static bool ClearProtocolChoice(string protocol, string progId)
        {
            var associationPath = UrlAssociationsRoot + "\\" + protocol;
            var changed = false;

            var latestProgId = ReadValue(associationPath + @"\UserChoiceLatest\ProgId", "ProgId");
            var latestRootProgId = ReadValue(associationPath + @"\UserChoiceLatest", "ProgId");
            var latestIsOurs =
                string.Equals(latestProgId, progId, StringComparison.OrdinalIgnoreCase)
                || (string.IsNullOrEmpty(latestProgId)
                    && string.Equals(latestRootProgId, progId, StringComparison.OrdinalIgnoreCase));
            if (latestIsOurs)
            {
                changed |= DeleteKey(associationPath + @"\UserChoiceLatest\ProgId", false);
                if (KeyExists(associationPath + @"\UserChoiceLatest\ProgId"))
                {
                    // The ProgId leaf always belongs to the choice we own; a
                    // second pass handles filters that refuse a direct delete.
                    DeleteKeyWithManagedFallback(associationPath + @"\UserChoiceLatest\ProgId");
                    changed = true;
                }

                changed |= DeleteKey(associationPath + @"\UserChoiceLatest", false);
                if (KeyExists(associationPath + @"\UserChoiceLatest"))
                {
                    DeleteKeyWithManagedFallback(associationPath + @"\UserChoiceLatest");
                    changed = true;
                }
            }

            var legacyProgId = ReadValue(associationPath + @"\UserChoice", "ProgId");
            if (string.Equals(legacyProgId, progId, StringComparison.OrdinalIgnoreCase))
            {
                changed |= DeleteKey(associationPath + @"\UserChoice", true);
                if (KeyExists(associationPath + @"\UserChoice"))
                {
                    throw new UnauthorizedAccessException(
                        "The legacy UserChoice key could not be removed.");
                }
            }

            var toastName = progId + "_" + protocol;
            try
            {
                using (var toasts = Registry.CurrentUser.OpenSubKey(ToastsPath, writable: true))
                {
                    if (toasts != null && toasts.GetValue(toastName, null) != null)
                    {
                        toasts.DeleteValue(toastName, false);
                        changed = true;
                    }
                }
            }
            catch (Exception)
            {
                // Toast cleanup is best-effort and never blocks unregistration.
            }

            return changed;
        }

        private static void TryRemoveChoiceKeys(string protocol, string progId)
        {
            try
            {
                ClearProtocolChoice(protocol, progId);
            }
            catch (Exception)
            {
                // Best effort rollback only.
            }
        }

        // ------------------------------------------------------------------
        //  UserChoiceLatest
        // ------------------------------------------------------------------

        private static bool WriteLatest(
            string protocol,
            string progId,
            string sid,
            string machineId,
            int machineClass,
            string salt)
        {
            var associationPath = UrlAssociationsRoot + "\\" + protocol;
            var latestPath = associationPath + @"\UserChoiceLatest";
            var progIdSubKeyPath = latestPath + @"\ProgId";

            var existingProgId = ReadValue(progIdSubKeyPath, "ProgId");
            var existingRootProgId = ReadValue(latestPath, "ProgId");
            var existingHash = ReadValue(latestPath, "Hash");
            var existingTicks = GetKeyLastWriteTime(progIdSubKeyPath);
            if (existingTicks >= 0
                && string.Equals(existingProgId, progId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(existingRootProgId, progId, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(existingHash))
            {
                var currentHash = ComputeLatestHash(
                    protocol, progId, existingTicks, sid, machineId, machineClass, salt);
                if (string.Equals(currentHash, existingHash, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            using (var latest = Registry.CurrentUser.CreateSubKey(latestPath))
            {
                if (latest == null)
                {
                    throw new InvalidOperationException("Could not create the UserChoiceLatest key.");
                }

                using (var progIdKey = latest.CreateSubKey("ProgId"))
                {
                    if (progIdKey == null)
                    {
                        throw new InvalidOperationException(
                            "Could not create the UserChoiceLatest\\ProgId key.");
                    }

                    // Writing the value stamps the subkey; its last-write time
                    // becomes part of the hash input.
                    progIdKey.SetValue("ProgId", progId, RegistryValueKind.String);
                }

                var ticks = GetKeyLastWriteTime(progIdSubKeyPath);
                if (ticks < 0)
                {
                    throw new InvalidOperationException(
                        "Could not read the UserChoiceLatest write time.");
                }

                var hash = ComputeLatestHash(
                    protocol, progId, ticks, sid, machineId, machineClass, salt);
                latest.SetValue("Hash", hash, RegistryValueKind.String);
                latest.SetValue("ProgId", progId, RegistryValueKind.String);
            }

            return true;
        }

        private static string ComputeLatestHash(
            string association,
            string progId,
            long fileTimeTicks,
            string sid,
            string machineId,
            int machineClass,
            string salt)
        {
            var timestampHex = FormatMillisecondFileTime(fileTimeTicks);
            var fields = new[]
            {
                association,
                sid,
                progId,
                timestampHex,
                salt,
                machineId
            };
            var order = FieldOrders[machineClass];
            var builder = new StringBuilder(256);
            for (var i = 0; i < order.Length; i++)
            {
                builder.Append(fields[order[i]]);
            }

            return UserChoiceHash.ComputeHashManaged(builder.ToString());
        }

        private static string FormatMillisecondFileTime(long fileTimeTicks)
        {
            // Match userchoicecore's SYSTEMTIME round-trip: whole milliseconds,
            // then the high and low dwords as lowercase hex.
            var whole = fileTimeTicks - (fileTimeTicks % 10000L);
            var value = unchecked((ulong)whole);
            return ((value >> 32).ToString("x8", CultureInfo.InvariantCulture))
                + ((value & 0xFFFFFFFFUL).ToString("x8", CultureInfo.InvariantCulture));
        }

        private static int GetHashSchemeVersion(string sid)
        {
            try
            {
                using (var machine = OpenLocalMachineForHashData())
                using (var key = machine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\SystemProtectedUserData\"
                    + sid + @"\AnyoneRead\AppDefaults"))
                {
                    if (key == null)
                    {
                        return 0;
                    }

                    var raw = key.GetValue("HashVersion");
                    if (raw is int)
                    {
                        return (int)raw;
                    }

                    int parsed;
                    return raw != null
                        && int.TryParse(
                            Convert.ToString(raw, CultureInfo.InvariantCulture),
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out parsed)
                        ? parsed
                        : 0;
                }
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static string GetMachineId()
        {
            using (var machine = OpenLocalMachineForHashData())
            using (var key = machine.OpenSubKey(@"SOFTWARE\Microsoft\SQMClient"))
            {
                var raw = key == null ? null : key.GetValue("MachineId") as string;
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return null;
                }

                return raw.Trim().Trim('{', '}');
            }
        }

        private static RegistryKey OpenLocalMachineForHashData()
        {
            // GameDrop runs as a 32-bit process on 64-bit Windows. These two
            // keys live in the 64-bit registry view, so ask for it explicitly.
            return RegistryKey.OpenBaseKey(
                RegistryHive.LocalMachine,
                Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Default);
        }

        private static int GetMachineClass(string machineId)
        {
            return machineId[machineId.Length - 1] % 3;
        }

        private static string GetSaltForClass(int machineClass)
        {
            lock (SaltSync)
            {
                string cached;
                if (SaltCache.TryGetValue(machineClass, out cached))
                {
                    return cached;
                }

                var guid = SaltGuids[machineClass];
                var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                var candidates = new List<string>();
                if (!string.IsNullOrWhiteSpace(windows))
                {
                    // Sysnative reaches the real System32 from a 32-bit process;
                    // it simply does not exist for 64-bit processes.
                    candidates.Add(Path.Combine(windows, "System32", "windows.storage.dll"));
                    candidates.Add(Path.Combine(windows, "Sysnative", "windows.storage.dll"));
                    candidates.Add(Path.Combine(windows, "SysWOW64", "windows.storage.dll"));
                    candidates.Add(Path.Combine(windows, "System32", "shell32.dll"));
                    candidates.Add(Path.Combine(windows, "Sysnative", "shell32.dll"));
                    candidates.Add(Path.Combine(windows, "SysWOW64", "shell32.dll"));
                }

                var salt = ReadSaltFromLibraries(candidates, guid);
                if (string.IsNullOrEmpty(salt))
                {
                    throw new InvalidOperationException(
                        "Could not read the association salt for machine class "
                        + machineClass + " from the Windows shell libraries.");
                }

                SaltCache[machineClass] = salt;
                return salt;
            }
        }

        private static string ReadSaltFromLibraries(IEnumerable<string> candidates, string guid)
        {
            foreach (var path in candidates)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    var bytes = File.ReadAllBytes(path);
                    var text = Encoding.Unicode.GetString(bytes);
                    var index = text.IndexOf(guid, StringComparison.OrdinalIgnoreCase);
                    if (index < 0)
                    {
                        continue;
                    }

                    var start = text.LastIndexOf('\0', index) + 1;
                    var end = text.IndexOf('\0', index);
                    if (end > start)
                    {
                        return text.Substring(start, end - start);
                    }
                }
                catch (Exception)
                {
                    // Try the next shell library.
                }
            }

            return null;
        }

        private enum CanaryResult
        {
            Ok,
            NoEntries,
            Mismatch
        }

        /// <summary>
        /// Recomputes one existing, Windows-written UserChoiceLatest entry
        /// before GameDrop writes its own. A rotation of the hash scheme then
        /// fails closed instead of storing a hash Windows would reject.
        /// </summary>
        private static CanaryResult CheckExistingHashes(
            string targetAssociation,
            string sid,
            string machineId,
            int machineClass,
            string salt)
        {
            var tested = 0;
            foreach (var rootPath in new[] { FileExtsRoot, UrlAssociationsRoot })
            {
                try
                {
                    using (var root = Registry.CurrentUser.OpenSubKey(rootPath))
                    {
                        if (root == null)
                        {
                            continue;
                        }

                        foreach (var association in root.GetSubKeyNames())
                        {
                            if (string.Equals(association, targetAssociation, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            var latestPath = rootPath + "\\" + association + @"\UserChoiceLatest";
                            string storedHash;
                            string progId;
                            using (var latest = Registry.CurrentUser.OpenSubKey(latestPath))
                            {
                                if (latest == null)
                                {
                                    continue;
                                }

                                storedHash = latest.GetValue("Hash") as string;
                                if (string.IsNullOrEmpty(storedHash))
                                {
                                    continue;
                                }

                                using (var progIdKey = latest.OpenSubKey("ProgId"))
                                {
                                    progId = progIdKey == null ? null : progIdKey.GetValue("ProgId") as string;
                                }
                            }

                            if (string.IsNullOrEmpty(progId))
                            {
                                continue;
                            }

                            var ticks = GetKeyLastWriteTime(latestPath + @"\ProgId");
                            if (ticks < 0)
                            {
                                continue;
                            }

                            tested++;
                            var computed = ComputeLatestHash(
                                association, progId, ticks, sid, machineId, machineClass, salt);
                            if (string.Equals(computed, storedHash, StringComparison.Ordinal))
                            {
                                return CanaryResult.Ok;
                            }
                        }
                    }
                }
                catch (Exception)
                {
                    // Unreadable roots are skipped; the remaining entries still
                    // decide whether the scheme can be verified.
                }
            }

            return tested == 0 ? CanaryResult.NoEntries : CanaryResult.Mismatch;
        }

        // ------------------------------------------------------------------
        //  Legacy UserChoice (Windows 7 through Windows 11 fallback)
        // ------------------------------------------------------------------

        private static bool WriteLegacy(string protocol, string progId, string sid)
        {
            var keyPath = UrlAssociationsRoot + "\\" + protocol + "\\UserChoice";
            var userExperience = GetLegacyUserExperience();

            var existingProgId = ReadValue(keyPath, "ProgId");
            var existingHash = ReadValue(keyPath, "Hash");
            var existingTicks = GetKeyLastWriteTime(keyPath);
            if (existingTicks >= 0
                && string.Equals(existingProgId, progId, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(existingHash))
            {
                var currentHash = ComputeLegacyHash(protocol, sid, progId, existingTicks, userExperience);
                if (string.Equals(currentHash, existingHash, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            var fileTime = DateTime.UtcNow.ToFileTimeUtc();
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var timestampHex = FormatMinuteFileTime(fileTime);
                var hash = ComputeLegacyHash(protocol, sid, progId, fileTime, userExperience);
                if (string.IsNullOrEmpty(hash))
                {
                    throw new InvalidOperationException("The legacy UserChoice hash input was too short.");
                }

                try
                {
                    DeleteKey(keyPath, true);
                }
                catch (Win32Exception)
                {
                    // Overwriting the values below still rewrites the key.
                }

                using (var key = Registry.CurrentUser.CreateSubKey(keyPath))
                {
                    if (key == null)
                    {
                        throw new InvalidOperationException("Could not create the UserChoice key.");
                    }

                    key.SetValue("Hash", hash, RegistryValueKind.String);
                    key.SetValue("ProgId", progId, RegistryValueKind.String);
                }

                var written = GetKeyLastWriteTime(keyPath);
                if (written < 0)
                {
                    throw new InvalidOperationException("Could not read the UserChoice write time.");
                }

                if (string.Equals(FormatMinuteFileTime(written), timestampHex, StringComparison.Ordinal))
                {
                    return true;
                }

                fileTime = written;
            }

            throw new InvalidOperationException(
                "The legacy UserChoice write kept crossing a minute boundary.");
        }

        private static string ComputeLegacyHash(
            string protocol,
            string sid,
            string progId,
            long fileTimeTicks,
            string userExperience)
        {
            var baseInfo = (protocol + sid + progId
                + FormatMinuteFileTime(fileTimeTicks)
                + userExperience).ToLowerInvariant();
            return UserChoiceHash.LegacyHash(baseInfo);
        }

        private static string FormatMinuteFileTime(long fileTimeTicks)
        {
            var minute = fileTimeTicks - (fileTimeTicks % 600000000L);
            var value = unchecked((ulong)minute);
            return ((value >> 32).ToString("x8", CultureInfo.InvariantCulture))
                + ((value & 0xFFFFFFFFUL).ToString("x8", CultureInfo.InvariantCulture));
        }

        private static string GetLegacyUserExperience()
        {
            if (!string.IsNullOrEmpty(_legacyUserExperience))
            {
                return _legacyUserExperience;
            }

            const string fallback =
                "User Choice set via Windows User Experience {D18B6DD5-6124-4341-9318-804003BAFA0B}";
            const string marker = "User Choice set via Windows User Experience";
            try
            {
                // The legacy algorithm has always read this 32-bit shell
                // library, which is SysWOW64 on 64-bit Windows.
                var folder = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
                var path = Path.Combine(folder, "Shell32.dll");
                var info = new FileInfo(path);
                if (info.Exists)
                {
                    var length = (int)Math.Min(info.Length, 5L * 1024 * 1024);
                    var buffer = new byte[length];
                    using (var stream = new FileStream(
                        path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        var read = 0;
                        while (read < length)
                        {
                            var chunk = stream.Read(buffer, read, length - read);
                            if (chunk <= 0)
                            {
                                break;
                            }

                            read += chunk;
                        }
                    }

                    var text = Encoding.Unicode.GetString(buffer);
                    var start = text.IndexOf(marker, StringComparison.Ordinal);
                    if (start >= 0)
                    {
                        var end = text.IndexOf('}', start);
                        if (end > start)
                        {
                            _legacyUserExperience = text.Substring(start, end - start + 1);
                            return _legacyUserExperience;
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Use the well-known Windows 10/11 string below.
            }

            _legacyUserExperience = fallback;
            return _legacyUserExperience;
        }

        // ------------------------------------------------------------------
        //  Shared registry helpers
        // ------------------------------------------------------------------

        private static bool SetToast(string progId, string protocol)
        {
            try
            {
                using (var toasts = Registry.CurrentUser.CreateSubKey(ToastsPath))
                {
                    if (toasts == null)
                    {
                        return false;
                    }

                    var name = progId + "_" + protocol;
                    var existing = toasts.GetValue(name);
                    if (existing is int && (int)existing == 0)
                    {
                        return false;
                    }

                    toasts.SetValue(name, 0, RegistryValueKind.DWord);
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string GetUserSid()
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    return identity == null || identity.User == null ? null : identity.User.Value;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string ReadValue(string path, string name)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(path, false))
            {
                return key == null
                    ? null
                    : key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            }
        }

        private static bool KeyExists(string path)
        {
            var handle = UIntPtr.Zero;
            var result = RegOpenKeyExW(Hkcu, path, 0, KeyQueryValue, out handle);
            if (result == 0)
            {
                RegCloseKey(handle);
                return true;
            }

            return result != ErrorFileNotFound;
        }

        /// <summary>
        /// Deletes a registry key under HKCU. The raw advapi32 call is used for
        /// UserChoice because UCPD's filter blocks the managed delete path on
        /// protected types; for ordinary leaves both paths behave alike.
        /// Returns true when the key existed and was removed.
        /// </summary>
        private static bool DeleteKey(string path, bool legacyUserChoice)
        {
            var handle = UIntPtr.Zero;
            if (RegOpenKeyExW(Hkcu, path, 0, KeyQueryValue, out handle) != 0)
            {
                return false;
            }

            RegCloseKey(handle);

            var result = RegDeleteKeyW(Hkcu, path);
            if (result == 0)
            {
                return true;
            }

            if (result == ErrorFileNotFound)
            {
                return false;
            }

            if (!legacyUserChoice)
            {
                DeleteKeyWithManagedFallback(path);
                return true;
            }

            throw new Win32Exception(result);
        }

        private static void DeleteKeyWithManagedFallback(string path)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(path, false))
                {
                    if (key == null)
                    {
                        return;
                    }
                }

                Registry.CurrentUser.DeleteSubKeyTree(path, false);
            }
            catch (Exception exception)
            {
                throw new UnauthorizedAccessException(
                    "The association key could not be removed: " + exception.Message,
                    exception);
            }
        }

        private static long GetKeyLastWriteTime(string path)
        {
            var handle = UIntPtr.Zero;
            if (RegOpenKeyExW(Hkcu, path, 0, KeyAllAccess, out handle) != 0)
            {
                return -1;
            }

            try
            {
                long fileTime;
                var result = RegQueryInfoKeyW(
                    handle,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    out fileTime);
                return result == 0 ? fileTime : -1;
            }
            finally
            {
                RegCloseKey(handle);
            }
        }

        private static UserChoiceWriteResult Fail(UserChoiceWriteResult result, string error)
        {
            result.Succeeded = false;
            result.Error = error;
            return result;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegOpenKeyExW(
            UIntPtr hKey,
            string subKey,
            int options,
            int samDesired,
            out UIntPtr result);

        [DllImport("advapi32.dll")]
        private static extern int RegQueryInfoKeyW(
            UIntPtr hKey,
            IntPtr lpClass,
            IntPtr lpcchClass,
            IntPtr lpReserved,
            IntPtr lpcSubKeys,
            IntPtr lpcbMaxSubKeyLen,
            IntPtr lpcbMaxClassLen,
            IntPtr lpcValues,
            IntPtr lpcbMaxValueNameLen,
            IntPtr lpcbMaxValueLen,
            IntPtr lpcbSecurityDescriptor,
            out long lpftLastWriteTime);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegDeleteKeyW(UIntPtr hKey, string subKey);

        [DllImport("advapi32.dll")]
        private static extern int RegCloseKey(UIntPtr hKey);
    }

    /// <summary>
    /// Managed implementation of the UserChoiceLatest token encoder, MD5 feed
    /// and dual mixers, plus the legacy UserChoice hash. Lookup tables are
    /// stored gzip+Base64 below so no external file is needed at runtime.
    /// </summary>
    internal static class UserChoiceHash
    {
        // Six lookup tables decoded from cssxn/UserChoiceLatestHashTables.inc
        // (MIT License, Copyright (c) 2026 cssxn).
        private const string TablesBlob =
            "H4sIAAAAAAAACtVdWY4cxxGNqowtt6peKNg0acMEfwz4S4AI6BAC9KEL6AKCfCkDPoAP5Evwh/NjZPUyPZohBS6S4r3pmp7prsp+FZnxIiNqaZpow3iaz0v6"
            + "xcK/sshnLvoHL/+bif7zr59/+PbvL4/Hw+GwW9dlWZbeW6u11lJKvoVfYU9Dfw3yZcCfizQwn0bArFb+/Pyv93j79t0Fd3d3d/QQX7969Xyfs6qMvRmNydbe"
            + "aJV5Tmmat9bHB5wxPmp+jOv70+Xty1rXtadpGsv2tP33QdysMZ83vP/1sXhqo80Ad+/e/ven7978828v/vTVce2t5Qf9/wl9lj6AT+J+5XpxcDTOX1iXfvz3"
            + "uUWEx+/984kAoUnT9OUfvwW+hM/8Hrh87vweUBC8j18kjgNpeiienIbCxUNK17h+AUXEmG7cWJN5BISAeBxCKSQeRfcRUAPiF9OSoCzH+Hwwj6KouHEgtsA8"
            + "H5hzJHVBcRmXJ1BYXDudY/N8mI5QWJyNOdJkDTw8H9jTKS5uaDYKjHOfs2jobidOnM7VKYoMYdkqTiKxed4UUygy7mnGtucprrtZZFEa/X4t8FJo7E81W4kc"
            + "MwfSpko5B+92Sizqrh6d51B5G0QpNs6xvRwoNk6y5DlTbIwZiJllo9jY0o1xbI1iQ5IMh4/PU4Qh7CkjasbnOQ54qml4/bwehabYuBwSj27PJO7mHl3mKamY"
            + "u1cKDmaxcTIFBQezqluJb89RV8o1PE9hViulUHCIsCKMzzFdMiuha2ADY/Jp4bP3ETdPoOBIal7id/spjzscEHjm3BaKjk3lc3iZp5EUe/xwRGwC4UeSzCuA"
            + "PYXNvKwUHeMoQu0A9hR3bQDjU8WtI/BU9dYpOsTYKoAuaVIvFYAnS84lfr+rsLYWX5dUBELnt+JS2VF0GDNEfDc2rTV8+k4mKhkgvp+vJKLoKEXVLH6/Jykd"
            + "ILwTs60A6SaxeF7iyyexWenxwxGxu68A41PY6gowPkV4WSB4igCUwUgUw4/ENLc9hcc4GgcxPl0dwd+Vs+8A9FNFK0K/q7gvAP6uKnlF4GlSC4AuqWlGGJ+j"
            + "DFYB5p8mUhB0yVQKRL+rGoK/m5oh6KcZ1wVhfJpZBdBPZykdQJdcuHeAfnfB8PemXbsC8GyTItTBVl55DXrN+y3WtKY9As9RTQ5/1tq4f8h+/4ziI2lFKNsQ"
            + "czkeKT5Ylx1A2CS2ugeYhhB7PkDwzBnCnsIdg6c4hL+L9B2EPbUeEHRJTDH63QqGPT1j8My1IsyXpEAc5iLlBqHzKhnDnoqhS6p5D2FPM4x+N4x5nbpi2NMd"
            + "w57ZIHja1CHyI2MMnTcpGP2uGLpkhqFLZgYRN80w9NMcY55sbivCvM7cO0J+ZFkhxqdP/gyh350dwo9cMOKRK0Y8csXQeTcMnXfDmM+7OUQ92R1E590XiPHp"
            + "eUWo03o2iOObnn2BGJ9FIcZnnjDqyTlh5O+ZM0TekcUg6ktZMeYhWW0HwdMUg6djxKPsGPEoZ8bQz+wIl+3SuMceQt2mTAWi/llSgciPimLkR6UUgLuHENUJ"
            + "ow5Wp7pC8OQMkXe0CeM8gXV1j3/3EKJpD3EaC6XdMwT5JF4w7Ckdg6c2DJ5WQXi2I4J8kvszhGkyeT5i8MS4XIa8HjB4tj0Ez2wYfpQdw49yxvCjXDD8KFcQ"
            + "P2oQ5RDKfYHwo4JxOReVjDFfKgUiLaZSMfyoNIjDcVQ6xGmAVA3D36tjxM2adxj9XnYY9qwY/l4biL/3hsFz6RDxqDFGHtcwLouk5hh5R8O4fJNagTg9hFrF"
            + "0M/WMPSzdYjL9Kl1DJ3vDHEZCnXB0PmuGPl7N4x41H2F8PeOcTot9YIRj3rFiEe9YcSj3ivE+Fwgvm1i2LNDnB/Sl4LR7zNGvrkwxjxkcYz8aCkYOr/UhtHv"
            + "S4bguU4Y/r6uDuFHuwkjj9tPGPp5xEjjaIfhRrTHON2GDgcMnkeIu3sTvXxJEPiWQDATff/mzT9eLEvOnnM2HV/loioyvnqb1Zh55hNEOJ3AnOb0GMwpze9B"
            + "mjmNtj4X2wd8ZjMXktM0TPDN69d/OeSsOvZYth0dOzLYbnuUpvt9vTSQ5umpdq8Nv/eTp+n03nR6TPM0XhmvXf/dni4vnVY8b7X9Pm8wfTROmz7ENgYmoq9f"
            + "vXq+P9lA5JEN5lsb3Ozskza4/HHahRtjXNc+7eNlxz+C9r297pv4SBs88dqwwf8Be/vZFVitAAA=";

        private static readonly uint[] SeedA = { 0x69FB0000U, 0x79F8A395U, 0x3CE8EC25U, 0x10FA9605U };
        private static readonly uint[] SeedB = { 0x12CEB96DU, 0x2B890000U, 0x5B9F0000U, 0x2C7C6901U };

        private const ulong Sentinel = 0xFBFFFFFFFFFFFFFFUL;
        private const ulong TokenA = 0xFE00000000000000UL;
        private const ulong TokenB = 0xFE00800000000000UL;
        private const ulong TokenC = 0xFF00000000000000UL;
        private const ulong TokenD = 0xFE007DFFFFFFFFFFUL;
        private const ulong TokenE = 0xFE00801F7FFFFFFFUL;
        private const uint SeenModulo = 0x2803U;
        private const uint SeenQwordCount = 161U;

        private static readonly byte[] ByteClass;
        private static readonly byte[] TokenRegion;
        private static readonly byte[] Fallback;
        private static readonly byte[] BitWidth;
        private static readonly byte[] ShortRewind;
        private static readonly byte[] LongRewind;

        static UserChoiceHash()
        {
            byte[] raw;
            using (var input = new MemoryStream(Convert.FromBase64String(TablesBlob)))
            using (var gzip = new GZipStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                gzip.CopyTo(output);
                raw = output.ToArray();
            }

            var position = 0;
            ByteClass = ReadChunk(raw, ref position);
            TokenRegion = ReadChunk(raw, ref position);
            Fallback = ReadChunk(raw, ref position);
            BitWidth = ReadChunk(raw, ref position);
            ShortRewind = ReadChunk(raw, ref position);
            LongRewind = ReadChunk(raw, ref position);
        }

        private static byte[] ReadChunk(byte[] source, ref int position)
        {
            var length = BitConverter.ToInt32(source, position);
            position += 4;
            var chunk = new byte[length];
            Buffer.BlockCopy(source, position, chunk, 0, length);
            position += length;
            return chunk;
        }

        // Lowercase ASCII only, matching the C-locale _wcslwr the OS applies
        // to the canonical input. Non-ASCII characters stay untouched.
        private static string AsciiLower(string value)
        {
            var characters = value.ToCharArray();
            for (var i = 0; i < characters.Length; i++)
            {
                if (characters[i] >= 'A' && characters[i] <= 'Z')
                {
                    characters[i] = (char)(characters[i] + 32);
                }
            }

            return new string(characters);
        }

        public static string ComputeHashManaged(string canonicalInput)
        {
            return HashFromPacked(EncodeManaged(AsciiLower(canonicalInput)));
        }

        public static ushort[] EncodeManaged(string lowered)
        {
            var input = lowered.ToCharArray();
            var state = new State();
            uint firstConsumed;
            FirstPass(state, input, input.Length, out firstConsumed);
            SecondPass(state, input, (int)firstConsumed, input.Length);
            state.Entries[0] = (ulong)state.TotalUnits | (state.Count << 32);

            var packed = new List<ushort>();
            foreach (var value in state.Entries)
            {
                for (var shift = 0; shift < 64; shift += 16)
                {
                    var part = (ushort)(value >> shift);
                    if (part != 0)
                    {
                        packed.Add(part);
                    }
                }
            }

            packed.Add(0);
            return packed.ToArray();
        }

        // The legacy UserChoice hash applies the same MD5 + two mixes to the
        // UTF-16 string plus its terminator instead of the token stream.
        public static string LegacyHash(string baseInfo)
        {
            var units = new ushort[baseInfo.Length + 1];
            for (var i = 0; i < baseInfo.Length; i++)
            {
                units[i] = baseInfo[i];
            }

            if (MixCount(units.Length * 2) < 2)
            {
                return string.Empty;
            }

            return HashFromPacked(units);
        }

        private static int MixCount(int byteLength)
        {
            var dwordLength = byteLength >> 2;
            return ((byteLength & 4) == 0) ? dwordLength : dwordLength - 1;
        }

        private static string HashFromPacked(ushort[] packed)
        {
            var bytes = new byte[packed.Length * 2];
            for (var i = 0; i < packed.Length; i++)
            {
                bytes[2 * i] = (byte)packed[i];
                bytes[2 * i + 1] = (byte)(packed[i] >> 8);
            }

            var md5 = new uint[4];
            using (var algorithm = MD5.Create())
            {
                var hash = algorithm.ComputeHash(bytes);
                for (var i = 0; i < 4; i++)
                {
                    md5[i] = BitConverter.ToUInt32(hash, i * 4);
                }
            }

            var mixCount = MixCount(bytes.Length);
            var dwords = new uint[(packed.Length + 1) / 2];
            for (var i = 0; i < dwords.Length; i++)
            {
                var low = packed[i * 2];
                var high = (i * 2 + 1 < packed.Length) ? packed[i * 2 + 1] : (ushort)0U;
                dwords[i] = low | ((uint)high << 16);
            }

            var pairA = new uint[2];
            var pairB = new uint[2];
            if (mixCount >= 2)
            {
                MixA(dwords, mixCount, md5, SeedA, pairA);
                MixB(dwords, mixCount, md5, SeedB, pairB);
            }

            var final8 = new byte[8];
            Array.Copy(BitConverter.GetBytes(pairA[0] ^ pairB[0]), 0, final8, 0, 4);
            Array.Copy(BitConverter.GetBytes(pairA[1] ^ pairB[1]), 0, final8, 4, 4);
            return Convert.ToBase64String(final8);
        }

        private sealed class State
        {
            public readonly List<ulong> Entries = new List<ulong>();
            public readonly ulong[] Seen = new ulong[SeenQwordCount];
            public ulong Last = Sentinel;
            public uint Repeat;
            public uint TotalUnits;

            public State()
            {
                Entries.Add(0UL);
            }

            public ulong Count
            {
                get { return (ulong)Entries.Count; }
            }
        }

        private static uint Idx(ulong value)
        {
            return (uint)(value % SeenModulo);
        }

        private static bool TestSeen(State state, ulong value)
        {
            var index = Idx(value);
            return (state.Seen[index >> 6] & (1UL << (int)(index & 63))) != 0;
        }

        private static void MarkSeen(State state, ulong value)
        {
            var index = Idx(value);
            state.Seen[index >> 6] |= (1UL << (int)(index & 63));
        }

        private static void Push(State state, ulong value)
        {
            state.Entries.Add(value);
        }

        private static bool FindPrevious(State state, ulong value, out ulong distance)
        {
            distance = 0;
            if (!TestSeen(state, value) || state.Count == 0)
            {
                return false;
            }

            var start = state.Count > 0x400 ? state.Count - 0x400 : 0;
            for (var index = state.Count - 1; ; --index)
            {
                if (state.Entries[(int)index] == value)
                {
                    distance = state.Count - index;
                    return true;
                }

                if (index == start)
                {
                    break;
                }
            }

            return false;
        }

        private static byte ClassFromWord(ushort character)
        {
            var high = (byte)(character >> 8);
            if (high != 0)
            {
                return (byte)(ByteClass[high] + 8);
            }

            return ByteClass[character & 0xFF];
        }

        private static bool BuildToken(
            char[] input,
            int cursor,
            int end,
            out ulong token,
            out byte kind,
            out byte length)
        {
            token = 0;
            kind = 0;
            length = 0;
            if (cursor >= end)
            {
                return false;
            }

            var code = TokenRegion[ClassFromWord(input[cursor]) + 256];
            var tokenLength = TokenRegion[code];
            if (cursor + tokenLength > end)
            {
                return false;
            }

            var tableBase = 168U * code;
            for (;;)
            {
                uint probeIndex = 0;
                if (tokenLength == 0)
                {
                    break;
                }

                var probe = cursor;
                var done = false;
                while ((ulong)input[probe] < (1UL << BitWidth[tableBase + probeIndex]))
                {
                    ++probeIndex;
                    ++probe;
                    if (probeIndex >= tokenLength)
                    {
                        done = true;
                        break;
                    }
                }

                if (done)
                {
                    break;
                }

                ++code;
                tableBase = 168U * code;
                tokenLength = TokenRegion[code];
                if (tokenLength > (uint)(end - cursor))
                {
                    break;
                }
            }

            var value = (ulong)(byte)code << 56;
            var shift = 56;
            for (uint i = 0; i < (byte)tokenLength; ++i)
            {
                shift -= BitWidth[tableBase + i];
                value |= (ulong)input[cursor + i] << shift;
            }

            token = value;
            kind = (byte)code;
            length = (byte)tokenLength;
            return true;
        }

        private static bool BuildTokenSecond(
            char[] input,
            int cursor,
            int end,
            out ulong token,
            out byte kind,
            out byte length)
        {
            token = 0;
            kind = 0;
            length = 0;
            if (cursor >= end)
            {
                return false;
            }

            var remain = (uint)(end - cursor);
            var code = TokenRegion[ClassFromWord(input[cursor]) + 256];
            var tokenLength = TokenRegion[code];
            if (tokenLength > remain)
            {
                code = Fallback[remain];
                tokenLength = TokenRegion[code];
            }

            var tableBase = 168U * code;
        retry:
            uint probeIndex = 0;
            if (tokenLength != 0)
            {
                var probe = cursor;
                while (probe < end)
                {
                    if ((ulong)input[probe] >= (1UL << BitWidth[tableBase + probeIndex]))
                    {
                        ++code;
                        tableBase = 168U * code;
                        tokenLength = TokenRegion[code];
                        if (tokenLength <= remain)
                        {
                            goto retry;
                        }

                        break;
                    }

                    ++probeIndex;
                    ++probe;
                    if (probeIndex >= tokenLength)
                    {
                        break;
                    }
                }
            }

            var value = (ulong)(byte)code << 56;
            var shift = 56;
            for (uint i = 0; i < (byte)tokenLength; ++i)
            {
                if (cursor + i >= end)
                {
                    break;
                }

                shift -= BitWidth[tableBase + i];
                value |= (ulong)input[cursor + i] << shift;
            }

            token = value;
            kind = (byte)code;
            length = (byte)tokenLength;
            return true;
        }

        private static bool TryFlushRepeat(
            State state,
            ref int cursor,
            ulong token,
            byte kind)
        {
            ulong distance;
            if (!FindPrevious(state, state.Last, out distance))
            {
                return false;
            }

            var repeat1 = state.Repeat - 1;
            ulong entry;
            if (distance >= 0x800)
            {
                var packed = (token >> 17) | ((ulong)repeat1 << 48) | TokenA;
                MarkSeen(state, packed);
                Push(state, packed);
                entry = state.Last;
            }
            else
            {
                entry = (token >> 27)
                    | ((ulong)((((uint)(ushort)distance - 1U) & 0x3FFU) | (repeat1 << 11)) << 37)
                    | TokenB;
            }

            MarkSeen(state, entry);
            Push(state, entry);
            state.Last = Sentinel;
            state.Repeat = 0;
            cursor -= (distance >= 0x800) ? LongRewind[kind] : ShortRewind[kind];
            return true;
        }

        private static void EmitFirst(
            State state,
            ref int cursor,
            int end,
            char[] input,
            ulong token,
            byte kind)
        {
            if (token == state.Last && state.Repeat < 0xFF)
            {
                ++state.Repeat;
                return;
            }

            if (state.Repeat != 0)
            {
                if (TryFlushRepeat(state, ref cursor, token, kind))
                {
                    return;
                }
            }
            else
            {
                ulong distance;
                if (FindPrevious(state, token, out distance) && cursor < end)
                {
                    var nextKind = TokenRegion[ClassFromWord(input[cursor]) + 256];
                    var entry = distance >= 0x800
                        ? token
                        : ((token >> 18) | ((distance - 1UL) << 46) | TokenC);
                    MarkSeen(state, entry);
                    Push(state, entry);
                    if (distance < 0x800)
                    {
                        cursor -= ShortRewind[nextKind + 256];
                    }

                    state.Last = token;
                    return;
                }
            }

            MarkSeen(state, token);
            Push(state, token);
            state.Last = token;
        }

        private static void EmitSecond(State state, ref int cursor, ulong token, byte kind)
        {
            if (token == state.Last && state.Repeat < 0xFF)
            {
                ++state.Repeat;
                return;
            }

            if (state.Repeat != 0 && TryFlushRepeat(state, ref cursor, token, kind))
            {
                return;
            }

            MarkSeen(state, token);
            Push(state, token);
            state.Last = token;
        }

        private static void FlushSecond(State state)
        {
            if (state.Repeat == 0)
            {
                return;
            }

            ulong entry;
            if (state.Last == Sentinel)
            {
                entry = ((ulong)state.Repeat << 48) | TokenD;
            }
            else
            {
                ulong distance;
                if (FindPrevious(state, state.Last, out distance) && distance != 0)
                {
                    entry = ((ulong)((((uint)(ushort)distance - 1U) & 0x3FFU) | ((state.Repeat - 1U) << 11)) << 37)
                        | TokenE;
                }
                else
                {
                    var repeatEntry = ((ulong)state.Repeat << 48) | TokenD;
                    MarkSeen(state, repeatEntry);
                    Push(state, repeatEntry);
                    entry = state.Last;
                }
            }

            MarkSeen(state, entry);
            Push(state, entry);
            state.Repeat = 0;
            state.Last = Sentinel;
        }

        private static void FirstPass(State state, char[] input, int count, out uint consumed)
        {
            var end = count;
            var cursor = 0;
            var result = (2249744775UL * (uint)count) >> 32;
            consumed = 0;
            var quota = (result + (((ulong)count - result) >> 1)) >> 7;
            while ((uint)quota > 1)
            {
                var limit = (uint)quota - 1;
                uint processed = 0;
                while (processed < limit)
                {
                    ulong token;
                    byte kind;
                    byte length;
                    if (!BuildToken(input, cursor, end, out token, out kind, out length))
                    {
                        break;
                    }

                    consumed += length;
                    cursor += length;
                    EmitFirst(state, ref cursor, end, input, token, kind);
                    ++processed;
                }

                result = (2249744775UL * (uint)(end - cursor)) >> 32;
                quota = ((uint)result + (((uint)(end - cursor) - (uint)result) >> 1)) >> 7;
            }
        }

        private static void SecondPass(State state, char[] input, int start, int end)
        {
            var cursor = start;
            while (cursor < end)
            {
                ulong token;
                byte kind;
                byte length;
                if (!BuildTokenSecond(input, cursor, end, out token, out kind, out length))
                {
                    break;
                }

                state.TotalUnits += length;
                cursor += length;
                EmitSecond(state, ref cursor, token, kind);
            }

            FlushSecond(state);
        }

        private static void MixA(
            uint[] words,
            int count,
            uint[] md5,
            uint[] seed,
            uint[] outPair)
        {
            unchecked
            {
                var md0 = md5[0] | 1U;
                var md1 = (md5[1] | 1U) + 0x13DB0000U;
                uint sum = 0, acc = 0;
                var index = 0;
                var loops = (((uint)count - 2U) >> 1) + 1U;
                var multiply = md0 + seed[0];
                while (loops-- != 0)
                {
                    acc += words[index];
                    var x = acc;
                    var high = x >> 16;
                    index += 2;
                    var t = x * multiply - high * seed[3];
                    var ss = t * seed[1] + (t >> 16) * 0x689B6B9FU;
                    var part1 = ss * 0xEA970001U - (ss >> 16) * 0x3C101569U;
                    var w = words[index - 1] + part1;
                    var t2 = w * md1 - (w >> 16) * seed[2];
                    var temp = t2 * 0x59C3AF2DU - (t2 >> 16) * 0x2232E0F1U;
                    acc = (temp >> 16) * 0x35BD1EC9U + temp * 0x1EC90001U;
                    sum += part1 + acc;
                }

                outPair[0] = acc;
                outPair[1] = sum;
            }
        }

        private static void MixB(
            uint[] words,
            int count,
            uint[] md5,
            uint[] seed,
            uint[] outPair)
        {
            unchecked
            {
                var md1 = md5[1] | 1U;
                var md0 = md5[0] | 1U;
                uint sum = 0, acc = 0;
                var index = 0;
                var loops = (((uint)count - 2U) >> 1) + 1U;
                while (loops-- != 0)
                {
                    var x = words[index] + acc;
                    index += 2;
                    var t = x * md0;
                    var a = t * 0xB1110000U - (t >> 16) * 0x30674EEFU;
                    var b = a * seed[2];
                    var c = b - (a >> 16) * 0x78F7A461U;
                    c = (c >> 16) * seed[0] - (a >> 16) * 0x164D0000U - b * 0x46930000U;
                    var d = (c >> 16) * 0x257E1D83U + c * 0x1D830000U;
                    var e = words[index - 1] + d;
                    var f = e * md1;
                    var g = f * 0x16F50000U - (f >> 16) * 0x5D8BE90BU;
                    var h = (g >> 16) * seed[3];
                    var ii = g * 0x69010000U + h;
                    var j = ii * seed[1];
                    var k = ((0U - h) - g * 0x69010000U) >> 16;
                    var m = k * 0x7C932B89U - j;
                    var nn = k * 0xF2310000U - (m >> 16) * 0x405B6097U;
                    nn += j * 0x60970000U;
                    acc = nn;
                    sum += d + acc;
                }

                outPair[0] = acc;
                outPair[1] = sum;
            }
        }
    }
}
