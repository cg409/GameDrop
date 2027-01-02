using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace GameDrop.App.Services
{
    /// <summary>
    /// Plan written by the running GameDrop for the short-lived update helper.
    /// Kept as a plain key=value file so the helper copy of GameDrop.exe needs
    /// no third-party serializer to read it.
    /// </summary>
    public sealed class UpdateApplyPlan
    {
        public string Version { get; set; }
        public string InstallDirectory { get; set; }
        public string PayloadDirectory { get; set; }
        public string BackupDirectory { get; set; }
        public string LogPath { get; set; }
        public string ResultPath { get; set; }
        public int ParentProcessId { get; set; }
        public int ParentWaitSeconds { get; set; } = 120;
        public bool Relaunch { get; set; } = true;
        public string LaunchExe { get; set; }
        public string LaunchArguments { get; set; }

        public void Write(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("A plan path is required.", nameof(path));
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var builder = new StringBuilder();
            Append(builder, "version", SingleLine(Version));
            Append(builder, "installDir", SingleLine(InstallDirectory));
            Append(builder, "payloadDir", SingleLine(PayloadDirectory));
            Append(builder, "backupDir", SingleLine(BackupDirectory));
            Append(builder, "logPath", SingleLine(LogPath));
            Append(builder, "resultPath", SingleLine(ResultPath));
            Append(builder, "parentPid", ParentProcessId.ToString(CultureInfo.InvariantCulture));
            Append(builder, "parentWaitSeconds", Math.Max(0, ParentWaitSeconds).ToString(CultureInfo.InvariantCulture));
            Append(builder, "relaunch", Relaunch ? "1" : "0");
            Append(builder, "launchExe", SingleLine(LaunchExe));
            Append(builder, "launchArgs", SingleLine(LaunchArguments));

            File.WriteAllText(path, builder.ToString(), new UTF8Encoding(false));
        }

        public static UpdateApplyPlan Read(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length == 0 || line[0] == '#')
                {
                    continue;
                }

                var separator = line.IndexOf('=');
                if (separator <= 0)
                {
                    continue;
                }

                var key = line.Substring(0, separator).Trim();
                var value = line.Substring(separator + 1);
                if (key.Length > 0)
                {
                    values[key] = value;
                }
            }

            var plan = new UpdateApplyPlan();
            plan.Version = GetTrimmed(values, "version");
            plan.InstallDirectory = GetTrimmed(values, "installDir");
            plan.PayloadDirectory = GetTrimmed(values, "payloadDir");
            plan.BackupDirectory = GetTrimmed(values, "backupDir");
            plan.LogPath = GetTrimmed(values, "logPath");
            plan.ResultPath = GetTrimmed(values, "resultPath");
            plan.ParentProcessId = GetInt(values, "parentPid", 0);
            plan.ParentWaitSeconds = GetInt(values, "parentWaitSeconds", 120);

            string relaunch;
            plan.Relaunch = !values.TryGetValue("relaunch", out relaunch)
                || IsTrue(relaunch);

            plan.LaunchExe = GetTrimmed(values, "launchExe");
            string launchArgs;
            plan.LaunchArguments = values.TryGetValue("launchArgs", out launchArgs)
                ? SingleLine(launchArgs)
                : string.Empty;
            return plan;
        }

        private static void Append(StringBuilder builder, string key, string value)
        {
            builder.Append(key).Append('=').Append(value ?? string.Empty).Append('\n');
        }

        private static string SingleLine(string value)
        {
            return (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
        }

        private static string GetTrimmed(Dictionary<string, string> values, string key)
        {
            string value;
            return values.TryGetValue(key, out value) ? value.Trim() : null;
        }

        private static int GetInt(Dictionary<string, string> values, string key, int fallback)
        {
            string text;
            int parsed;
            if (values.TryGetValue(key, out text)
                && int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
            {
                return parsed;
            }

            return fallback;
        }

        private static bool IsTrue(string value)
        {
            var text = (value ?? string.Empty).Trim();
            return string.Equals(text, "1", StringComparison.Ordinal)
                || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(text, "yes", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Outcome the helper leaves for the restarted GameDrop so it can show a
    /// short toast (for example "GameDrop updated to 1.0.0.").
    /// </summary>
    public sealed class UpdateApplyResult
    {
        public bool Succeeded { get; set; }
        public string Version { get; set; }
        public string Message { get; set; }

        /// <summary>
        /// True when retrying in place will not help and the UI should offer
        /// the release page (for example when the app folder is not writable).
        /// </summary>
        public bool UseReleasePage { get; set; }

        public void WriteFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var builder = new StringBuilder();
            builder.Append("status=").Append(Succeeded ? "succeeded" : "failed").Append('\n');
            builder.Append("version=").Append(OneLine(Version)).Append('\n');
            builder.Append("message=").Append(OneLine(Message)).Append('\n');
            builder.Append("fallback=").Append(UseReleasePage ? "1" : "0").Append('\n');
            File.WriteAllText(path, builder.ToString(), new UTF8Encoding(false));
        }

        public static UpdateApplyResult ReadFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                var line = raw.TrimEnd('\r');
                var separator = line.IndexOf('=');
                if (separator <= 0)
                {
                    continue;
                }

                values[line.Substring(0, separator).Trim()] = line.Substring(separator + 1);
            }

            string status;
            if (!values.TryGetValue("status", out status))
            {
                return null;
            }

            string version;
            string message;
            string fallback;
            return new UpdateApplyResult
            {
                Succeeded = string.Equals(status.Trim(), "succeeded", StringComparison.OrdinalIgnoreCase),
                Version = values.TryGetValue("version", out version) ? version.Trim() : null,
                Message = values.TryGetValue("message", out message) ? message.Trim() : null,
                UseReleasePage = values.TryGetValue("fallback", out fallback) && IsTrue(fallback)
            };
        }

        private static string OneLine(string value)
        {
            return (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        }

        private static bool IsTrue(string value)
        {
            var text = (value ?? string.Empty).Trim();
            return string.Equals(text, "1", StringComparison.Ordinal)
                || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(text, "yes", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Runs in a short-lived copy of GameDrop.exe placed outside the install
    /// folder (for example under %LOCALAPPDATA%\GameDrop\updates). The copy
    /// waits for the main GameDrop process to exit, replaces the app files with
    /// the staged payload, rolls back on failure, leaves a result note and
    /// relaunches GameDrop. Only System.* APIs are used so the helper copy runs
    /// without the bundled third-party DLLs.
    /// </summary>
    public static class UpdateApplyHost
    {
        public const string ArgumentName = "--apply-update";
        public const string ResultFileName = "last-result.txt";
        private const int UnlockWaitSeconds = 5;

        public static bool IsApplyInvocation(string[] arguments)
        {
            if (arguments == null)
            {
                return false;
            }

            foreach (var argument in arguments)
            {
                if (string.Equals(argument, ArgumentName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static string FindPlanPath(string[] arguments)
        {
            if (arguments == null)
            {
                return null;
            }

            for (var index = 0; index < arguments.Length; index++)
            {
                if (!string.Equals(arguments[index], ArgumentName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (index + 1 < arguments.Length && !string.IsNullOrWhiteSpace(arguments[index + 1]))
                {
                    return arguments[index + 1].Trim().Trim('"');
                }
            }

            return null;
        }

        public static int Run(string planPath)
        {
            UpdateApplyPlan plan = null;
            HelperLog log = null;
            try
            {
                if (string.IsNullOrWhiteSpace(planPath))
                {
                    return 2;
                }

                plan = UpdateApplyPlan.Read(planPath);
                if (plan == null)
                {
                    return 2;
                }

                log = new HelperLog(plan.LogPath);
                log.Write("Update helper started for version " + (plan.Version ?? "unknown")
                    + ". Install folder: " + plan.InstallDirectory
                    + ". Payload: " + plan.PayloadDirectory);

                bool validationUsesReleasePage;
                var validationError = ValidatePlan(plan, out validationUsesReleasePage);
                if (validationError != null)
                {
                    log.Write("Invalid update plan: " + validationError);
                    WriteResultQuietly(plan, false, validationError, log, validationUsesReleasePage);
                    if (plan.Relaunch)
                    {
                        TryRelaunch(plan, log, "GameDrop");
                    }

                    return 1;
                }

                if (plan.ParentProcessId > 0)
                {
                    log.Write("Waiting for GameDrop process " + plan.ParentProcessId + " to exit.");
                    if (!WaitForProcessExit(plan.ParentProcessId, plan.ParentWaitSeconds))
                    {
                        log.Write("GameDrop did not exit within " + plan.ParentWaitSeconds
                            + " seconds; the update was cancelled.");
                        return 1;
                    }

                    log.Write("GameDrop exited; starting file replacement.");
                }

                string writeError;
                if (!ProbeWritable(plan.InstallDirectory, out writeError))
                {
                    return FailAfterExit(
                        plan,
                        null,
                        log,
                        "GameDrop can't update itself because its app folder isn't writable ("
                            + plan.InstallDirectory + "): " + writeError
                            + " Open the release page to download the latest ZIP instead.",
                        true);
                }

                var existingExe = Path.Combine(plan.InstallDirectory, "GameDrop.exe");
                if (File.Exists(existingExe) && !WaitForFileUnlock(existingExe, UnlockWaitSeconds))
                {
                    string ignoredError;
                    if (!ProbeWritable(plan.InstallDirectory, out ignoredError))
                    {
                        return FailAfterExit(
                            plan,
                            null,
                            log,
                            "GameDrop can't update itself because its app folder isn't writable ("
                                + plan.InstallDirectory + "): " + ignoredError
                                + " Open the release page to download the latest ZIP instead.",
                            true);
                    }

                    return FailAfterExit(
                        plan,
                        null,
                        log,
                        "Some GameDrop files are still in use. Close any other GameDrop window or finish the running installation, then press Update now again.",
                        false);
                }

                var files = CollectPayloadFiles(plan.PayloadDirectory);
                if (files.Count == 0)
                {
                    return FailAfterExit(plan, null, log, "The update package is empty.", false);
                }

                Directory.CreateDirectory(plan.BackupDirectory);
                var applied = new List<AppliedFile>();
                string applyError = null;
                var applyFailedForPermissions = false;
                try
                {
                    foreach (var file in files)
                    {
                        var target = Path.Combine(plan.InstallDirectory, file.RelativePath);
                        EnsureInside(plan.InstallDirectory, target);
                        var backup = Path.Combine(plan.BackupDirectory, file.RelativePath);
                        var existed = File.Exists(target);
                        if (existed)
                        {
                            var backupDirectory = Path.GetDirectoryName(backup);
                            if (!string.IsNullOrEmpty(backupDirectory))
                            {
                                Directory.CreateDirectory(backupDirectory);
                            }

                            if (File.Exists(backup))
                            {
                                ClearReadOnly(backup);
                            }

                            File.Copy(target, backup, true);
                        }

                        var record = new AppliedFile
                        {
                            RelativePath = file.RelativePath,
                            Existed = existed
                        };
                        applied.Add(record);

                        var targetDirectory = Path.GetDirectoryName(target);
                        if (!string.IsNullOrEmpty(targetDirectory))
                        {
                            Directory.CreateDirectory(targetDirectory);
                        }

                        if (existed)
                        {
                            ClearReadOnly(target);
                        }

                        File.Copy(file.SourcePath, target, true);
                    }
                }
                catch (Exception exception)
                {
                    applyError = exception.Message;
                    applyFailedForPermissions = exception is UnauthorizedAccessException;
                }

                if (applyError != null)
                {
                    log.Write("File replacement failed: " + applyError);
                    var applyMessage = "The update could not be installed: " + applyError;
                    if (applyFailedForPermissions)
                    {
                        applyMessage += " GameDrop's app folder may not be writable. Open the release page to download the latest ZIP instead.";
                    }

                    return FailAfterExit(plan, applied, log, applyMessage, applyFailedForPermissions);
                }

                log.Write("Replaced " + applied.Count + " files in " + plan.InstallDirectory + ".");

                // Write the success note before launching the new GameDrop so
                // the new process always finds it.
                WriteResultQuietly(plan, true, null, log, false);

                if (plan.Relaunch)
                {
                    try
                    {
                        StartApp(plan, log, "updated GameDrop");
                    }
                    catch (Exception exception)
                    {
                        log.Write("The updated GameDrop could not be started: " + exception.Message);
                        var rollbackOk = Rollback(plan, applied, log);
                        var message = "The update could not be started: " + exception.Message;
                        if (!rollbackOk)
                        {
                            message += " Some files could not be restored; download the latest ZIP from the release page if GameDrop does not start.";
                        }
                        else
                        {
                            message += " The previous version was restored.";
                        }

                        WriteResultQuietly(plan, false, message, log, !rollbackOk);
                        if (plan.Relaunch)
                        {
                            TryRelaunch(plan, log, "restored GameDrop");
                        }

                        return 1;
                    }
                }

                TryDeleteDirectory(plan.BackupDirectory, log);
                log.Write("Update complete.");
                return 0;
            }
            catch (Exception exception)
            {
                try
                {
                    log?.Write("Update helper failed unexpectedly: " + exception);
                }
                catch (Exception)
                {
                    // Best effort only.
                }

                try
                {
                    if (plan != null)
                    {
                        WriteResultQuietly(plan, false, "The update helper stopped unexpectedly: " + exception.Message, log, true);
                    }
                }
                catch (Exception)
                {
                    // Best effort only.
                }

                return 1;
            }
        }

        private static string ValidatePlan(UpdateApplyPlan plan, out bool useReleasePage)
        {
            useReleasePage = false;
            if (string.IsNullOrWhiteSpace(plan.InstallDirectory) || !Directory.Exists(plan.InstallDirectory))
            {
                useReleasePage = true;
                return "The GameDrop folder no longer exists. Open the release page to download the latest ZIP.";
            }

            if (string.IsNullOrWhiteSpace(plan.PayloadDirectory) || !Directory.Exists(plan.PayloadDirectory))
            {
                return "The downloaded update files are missing. Press Update now again.";
            }

            if (string.IsNullOrWhiteSpace(plan.BackupDirectory) || string.IsNullOrWhiteSpace(plan.ResultPath))
            {
                return "The update plan is incomplete.";
            }

            if (!File.Exists(Path.Combine(plan.PayloadDirectory, "GameDrop.exe")))
            {
                return "The downloaded update does not contain GameDrop.exe.";
            }

            if (string.IsNullOrWhiteSpace(plan.LaunchExe))
            {
                plan.LaunchExe = Path.Combine(plan.InstallDirectory, "GameDrop.exe");
            }

            return null;
        }

        private static bool ProbeWritable(string directory, out string error)
        {
            error = null;
            var probe = Path.Combine(
                directory,
                ".gamedrop-helper-check-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    // Creating the probe file is enough to prove the folder is writable.
                }

                return true;
            }
            catch (UnauthorizedAccessException)
            {
                error = "access was denied.";
                return false;
            }
            catch (IOException exception)
            {
                error = exception.Message;
                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(probe))
                    {
                        File.Delete(probe);
                    }
                }
                catch (Exception)
                {
                    // A leftover empty probe file is harmless.
                }
            }
        }

        private static int FailAfterExit(
            UpdateApplyPlan plan,
            List<AppliedFile> applied,
            HelperLog log,
            string message,
            bool useReleasePage)
        {
            var rollbackOk = true;
            if (applied != null && applied.Count > 0)
            {
                rollbackOk = Rollback(plan, applied, log);
            }

            var finalMessage = message;
            if (applied != null && applied.Count > 0)
            {
                if (rollbackOk)
                {
                    if (finalMessage.IndexOf("restored", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        finalMessage += " The previous version was restored.";
                    }
                }
                else
                {
                    finalMessage += " Some files could not be restored; download the latest ZIP from the release page if GameDrop does not start.";
                    useReleasePage = true;
                }
            }

            log?.Write("Update failed: " + finalMessage);
            WriteResultQuietly(plan, false, finalMessage, log, useReleasePage);

            if (plan.Relaunch)
            {
                TryRelaunch(plan, log, "GameDrop");
            }

            return 1;
        }

        private static bool Rollback(UpdateApplyPlan plan, List<AppliedFile> applied, HelperLog log)
        {
            var ok = true;
            for (var index = applied.Count - 1; index >= 0; index--)
            {
                var file = applied[index];
                try
                {
                    var target = Path.Combine(plan.InstallDirectory, file.RelativePath);
                    EnsureInside(plan.InstallDirectory, target);
                    if (file.Existed)
                    {
                        var backup = Path.Combine(plan.BackupDirectory, file.RelativePath);
                        if (!File.Exists(backup))
                        {
                            ok = false;
                            log?.Write("Rollback could not find the backup for " + file.RelativePath + ".");
                            continue;
                        }

                        var targetDirectory = Path.GetDirectoryName(target);
                        if (!string.IsNullOrEmpty(targetDirectory))
                        {
                            Directory.CreateDirectory(targetDirectory);
                        }

                        if (File.Exists(target))
                        {
                            ClearReadOnly(target);
                        }

                        File.Copy(backup, target, true);
                    }
                    else if (File.Exists(target))
                    {
                        ClearReadOnly(target);
                        File.Delete(target);
                    }
                }
                catch (Exception exception)
                {
                    ok = false;
                    log?.Write("Rollback failed for " + file.RelativePath + ": " + exception.Message);
                }
            }

            return ok;
        }

        private static void TryRelaunch(UpdateApplyPlan plan, HelperLog log, string label)
        {
            try
            {
                StartApp(plan, log, label);
            }
            catch (Exception exception)
            {
                log?.Write("Could not restart " + label + ": " + exception.Message);
            }
        }

        private static void StartApp(UpdateApplyPlan plan, HelperLog log, string label)
        {
            var exe = string.IsNullOrWhiteSpace(plan.LaunchExe)
                ? Path.Combine(plan.InstallDirectory, "GameDrop.exe")
                : plan.LaunchExe;
            if (!File.Exists(exe))
            {
                throw new FileNotFoundException("The launch program was not found: " + exe, exe);
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = plan.LaunchArguments ?? string.Empty,
                WorkingDirectory = plan.InstallDirectory,
                UseShellExecute = false
            };
            var process = Process.Start(startInfo);
            if (process == null)
            {
                throw new InvalidOperationException("The launch program did not start.");
            }

            var pid = 0;
            try
            {
                pid = process.Id;
            }
            catch (Exception)
            {
                // The process started even if its id could not be read.
            }

            process.Dispose();
            log?.Write("Started " + label + (pid > 0 ? " (PID " + pid + ")." : "."));
        }

        private static bool WaitForProcessExit(int processId, int seconds)
        {
            try
            {
                using (var process = Process.GetProcessById(processId))
                {
                    if (process.HasExited)
                    {
                        return true;
                    }

                    var timeout = Math.Max(0, seconds) * 1000;
                    if (timeout <= 0)
                    {
                        timeout = 1;
                    }

                    return process.WaitForExit(timeout);
                }
            }
            catch (ArgumentException)
            {
                // The process already exited.
                return true;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }

        private static bool WaitForFileUnlock(string path, int seconds)
        {
            var deadline = DateTime.UtcNow.AddSeconds(Math.Max(0, seconds));
            while (true)
            {
                try
                {
                    using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        return true;
                    }
                }
                catch (FileNotFoundException)
                {
                    return true;
                }
                catch (DirectoryNotFoundException)
                {
                    return true;
                }
                catch (IOException)
                {
                    // Still held open by a running process.
                }
                catch (UnauthorizedAccessException)
                {
                    // Keep polling until the deadline, then report the folder as not writable.
                }

                if (DateTime.UtcNow >= deadline)
                {
                    return false;
                }

                Thread.Sleep(200);
            }
        }

        private static List<PayloadFile> CollectPayloadFiles(string payloadDirectory)
        {
            var payloadRoot = Path.GetFullPath(payloadDirectory);
            var rootPrefix = EnsureTrailingSeparator(payloadRoot);
            var files = new List<PayloadFile>();
            foreach (var source in Directory.GetFiles(payloadRoot, "*", SearchOption.AllDirectories))
            {
                var full = Path.GetFullPath(source);
                if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                files.Add(new PayloadFile
                {
                    SourcePath = full,
                    RelativePath = full.Substring(rootPrefix.Length)
                });
            }

            files.Sort(delegate(PayloadFile left, PayloadFile right)
            {
                var leftIsExe = string.Equals(left.RelativePath, "GameDrop.exe", StringComparison.OrdinalIgnoreCase);
                var rightIsExe = string.Equals(right.RelativePath, "GameDrop.exe", StringComparison.OrdinalIgnoreCase);
                if (leftIsExe != rightIsExe)
                {
                    return leftIsExe ? -1 : 1;
                }

                return string.Compare(left.RelativePath, right.RelativePath, StringComparison.OrdinalIgnoreCase);
            });
            return files;
        }

        private static void EnsureInside(string rootDirectory, string targetPath)
        {
            var rootPrefix = EnsureTrailingSeparator(Path.GetFullPath(rootDirectory));
            var fullTarget = Path.GetFullPath(targetPath);
            if (!fullTarget.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The update tried to write outside the GameDrop folder.");
            }
        }

        private static string EnsureTrailingSeparator(string path)
        {
            var full = Path.GetFullPath(path);
            return full.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? full
                : full + Path.DirectorySeparatorChar;
        }

        private static void ClearReadOnly(string path)
        {
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                }
            }
            catch (Exception)
            {
                // Let the following copy/delete report any real failure.
            }
        }

        private static void WriteResultQuietly(
            UpdateApplyPlan plan,
            bool succeeded,
            string message,
            HelperLog log,
            bool useReleasePage)
        {
            if (plan == null || string.IsNullOrWhiteSpace(plan.ResultPath))
            {
                return;
            }

            try
            {
                new UpdateApplyResult
                {
                    Succeeded = succeeded,
                    Version = plan.Version,
                    Message = message,
                    UseReleasePage = useReleasePage
                }.WriteFile(plan.ResultPath);
            }
            catch (Exception exception)
            {
                log?.Write("The update result file could not be written: " + exception.Message);
            }
        }

        private static void TryDeleteDirectory(string path, HelperLog log)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                if (Directory.Exists(path))
                {
                    ClearReadOnlyTree(path);
                    Directory.Delete(path, true);
                }
            }
            catch (Exception exception)
            {
                log?.Write("The update backup folder could not be removed: " + exception.Message);
            }
        }

        private static void ClearReadOnlyTree(string directory)
        {
            try
            {
                foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var attributes = File.GetAttributes(file);
                        if ((attributes & FileAttributes.ReadOnly) != 0)
                        {
                            File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                        }
                    }
                    catch (Exception)
                    {
                        // Let Directory.Delete report any file that still cannot be removed.
                    }
                }
            }
            catch (Exception)
            {
                // Let Directory.Delete report any unreadable folder.
            }
        }

        private sealed class PayloadFile
        {
            public string SourcePath;
            public string RelativePath;
        }

        private sealed class AppliedFile
        {
            public string RelativePath;
            public bool Existed;
        }

        private sealed class HelperLog
        {
            private readonly string _path;

            public HelperLog(string path)
            {
                _path = string.IsNullOrWhiteSpace(path) ? null : path;
                if (_path == null)
                {
                    return;
                }

                try
                {
                    var directory = Path.GetDirectoryName(Path.GetFullPath(_path));
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }
                }
                catch (Exception)
                {
                    _path = null;
                }
            }

            public void Write(string message)
            {
                if (_path == null)
                {
                    return;
                }

                try
                {
                    var line = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)
                        + " [Update helper] " + message + Environment.NewLine;
                    File.AppendAllText(_path, line, new UTF8Encoding(false));
                }
                catch (Exception)
                {
                    // Logging must never break the helper.
                }
            }
        }
    }
}
