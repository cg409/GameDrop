using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace GameDrop.App.Services
{
    /// <summary>
    /// Runs in the short-lived elevated GameDrop process launched with
    /// "runas". For FitGirl repacks it runs the bundled arc-unpack engine with
    /// a hidden console so the engine draws its live bars and the helper can
    /// report real percentage, speed and ETA. Other installers (and FitGirl
    /// repacks when the engine is missing) use the silent Inno Setup path.
    /// A cancel marker file written by GameDrop stops the installer and its
    /// child processes at any point. Progress is recorded in a status file
    /// for the desktop app to monitor.
    /// </summary>
    public static class InstallHelperHost
    {
        public const string ArgumentName = "--install-helper";
        public const string WaitingForDownloadMessage = "Waiting for the download to finish…";
        public const string WaitingForDownloadActivity = "The installer will start when the download completes…";
        private const int SnapshotProcesses = 0x00000002;
        private const int PollMilliseconds = 250;
        private const int WaitForStartPollMilliseconds = 120;
        private const int EngineStatusIntervalMs = 300;
        private const int HeartbeatIntervalMs = 500;
        private const double EngineCancelKillDelaySeconds = 8.0;
        private const double EngineCancelGiveUpSeconds = 25.0;
        private const double InnoCancelKillRetrySeconds = 1.5;
        private const double InnoCancelGiveUpSeconds = 25.0;

        private static readonly Regex PhaseRegex = new Regex(@"^==\s+(.+?)\s+==$", RegexOptions.Compiled);

        public static bool IsHelperInvocation(string[] arguments)
        {
            return arguments != null
                && arguments.Any(argument => string.Equals(argument, ArgumentName, StringComparison.OrdinalIgnoreCase));
        }

        public static string FindRequestPath(string[] arguments)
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

        public static int Run(string requestPath)
        {
            FileLog log = null;
            InstallHelperRequest request = null;
            InstallHelperStatus status = null;

            try
            {
                if (string.IsNullOrWhiteSpace(requestPath))
                {
                    return 2;
                }

                request = InstallJobProtocol.ReadRequest(requestPath);
                if (request == null || string.IsNullOrWhiteSpace(request.StatusPath))
                {
                    return 2;
                }

                if (request.WaitForStart)
                {
                    if (string.IsNullOrWhiteSpace(request.StartRequestPath)
                        || string.IsNullOrWhiteSpace(request.StartMarkerPath))
                    {
                        return 2;
                    }
                }
                else if (string.IsNullOrWhiteSpace(request.InstallerPath)
                    || string.IsNullOrWhiteSpace(request.InstallPath))
                {
                    return 2;
                }

                log = new FileLog(request.HelperLogPath);
                var now = DateTimeOffset.Now;
                status = new InstallHelperStatus
                {
                    JobId = request.JobId,
                    State = InstallJobStates.Running,
                    Message = "Starting the installer…",
                    Phase = InstallPhases.Starting,
                    Activity = "Waiting for the installer to initialize…",
                    HelperPid = Process.GetCurrentProcess().Id,
                    HelperLogPath = request.HelperLogPath,
                    InstallerLogPath = request.InstallerLogPath,
                    StartedAt = now,
                    UpdatedAt = now,
                    DependenciesHandled = request.DependenciesHandled
                };

                if (request.WaitForStart)
                {
                    // The elevated helper is launched when the download starts so
                    // the user grants administrator permission right away. It waits
                    // here for the download to finish and for GameDrop to hand over
                    // the fully resolved install request, then installs immediately
                    // with no second UAC prompt.
                    log.Write("Helper started in waiting mode. Elevation accepted by the user.");
                    log.Write("Waiting request: " + requestPath);
                    log.Write("Waiting for download: " + (request.Title ?? string.Empty));
                    status.Message = WaitingForDownloadMessage;
                    status.Activity = WaitingForDownloadActivity;
                    WriteStatus(request, status, log);

                    var startedRequest = WaitForStartRequest(request, status, log);
                    if (startedRequest == null)
                    {
                        return 0;
                    }

                    request = startedRequest;
                    var installStartedAt = DateTimeOffset.Now;
                    status.JobId = request.JobId;
                    status.Message = "Starting the installer…";
                    status.Activity = "Waiting for the installer to initialize…";
                    status.HelperLogPath = request.HelperLogPath ?? status.HelperLogPath;
                    status.InstallerLogPath = request.InstallerLogPath;
                    status.StartedAt = installStartedAt;
                    status.UpdatedAt = installStartedAt;
                    status.DependenciesHandled = request.DependenciesHandled;
                    status.ElapsedSeconds = 0;
                    log.Write("Download finished. Starting the installer.");
                }

                log.Write("Helper started. Elevation accepted by the user.");
                log.Write("Request: " + requestPath);
                log.Write("Installer: " + request.InstallerPath);
                log.Write("Install folder: " + request.InstallPath);
                log.Write("Kind: " + request.InstallerKind
                    + ", FitGirl: " + request.IsFitGirl
                    + ", modern components: " + request.ModernComponents);

                if (string.IsNullOrWhiteSpace(request.InstallerPath) || string.IsNullOrWhiteSpace(request.InstallPath))
                {
                    return Finish(request, status, InstallJobStates.Failed,
                        "The install request was incomplete. Press Install to try again.", null, log, null);
                }

                WriteStatus(request, status, log);

                if (!File.Exists(request.InstallerPath))
                {
                    return Finish(request, status, InstallJobStates.Failed, "The installer file is missing.", null, log, null);
                }

                if (!Directory.Exists(Path.GetDirectoryName(request.InstallerPath)))
                {
                    return Finish(request, status, InstallJobStates.Failed, "The installer folder is missing.", null, log, null);
                }

                try
                {
                    Directory.CreateDirectory(request.InstallPath);
                    var logDirectory = Path.GetDirectoryName(request.InstallerLogPath);
                    if (!string.IsNullOrWhiteSpace(logDirectory))
                    {
                        Directory.CreateDirectory(logDirectory);
                    }

                    var engineCache = InstallEngine.ResolveEngineCachePath(request);
                    if (!string.IsNullOrWhiteSpace(engineCache))
                    {
                        Directory.CreateDirectory(engineCache);
                    }
                }
                catch (Exception exception)
                {
                    log.Write("Could not prepare install/log folders: " + exception.Message);
                }

                if (!request.DependenciesHandled)
                {
                    var dependencyExit = RunDependencyPhase(request, status, log);
                    if (dependencyExit.HasValue)
                    {
                        return dependencyExit.Value;
                    }
                }

                if (request.IsFitGirl)
                {
                    var enginePath = InstallEngine.ResolveHelperEnginePath(request);
                    if (!string.IsNullOrWhiteSpace(enginePath) && File.Exists(enginePath))
                    {
                        return RunEngineJob(request, enginePath, status, log);
                    }

                    log.Write("The FitGirl install engine was not found"
                        + (string.IsNullOrWhiteSpace(enginePath) ? "." : " at '" + enginePath + "'.")
                        + " Falling back to the silent Inno Setup installer.");
                }
                else
                {
                    log.Write("Using the silent Inno Setup installer path.");
                }

                return RunInnoJob(request, status, log);
            }
            catch (Exception exception)
            {
                try
                {
                    log?.Write("Helper failed unexpectedly: " + exception);
                }
                catch
                {
                    // Best effort only.
                }

                if (request != null && status != null)
                {
                    return Finish(request, status, InstallJobStates.Failed,
                        "The install helper stopped unexpectedly: " + exception.Message, null, log, null);
                }

                return 2;
            }
        }

        /// <summary>
        /// Polls while a pre-authorized helper waits at download start. Returns
        /// the full install request written by GameDrop when the download
        /// finishes, or null after a terminal status has been written because
        /// the wait was cancelled / GameDrop closed / the start request was bad.
        /// </summary>
        private static InstallHelperRequest WaitForStartRequest(
            InstallHelperRequest request,
            InstallHelperStatus status,
            FileLog log)
        {
            while (true)
            {
                if (HasCancelMarker(request))
                {
                    log?.Write("Cancel requested while waiting for the download.");
                    Finish(request, status, InstallJobStates.Cancelled, AutoInstallService.CancelledMessage, null, log, null);
                    return null;
                }

                if (request.ParentPid > 0 && !IsProcessAlive(request.ParentPid))
                {
                    log?.Write("GameDrop closed while waiting for the download; stopping the waiting helper.");
                    Finish(request, status, InstallJobStates.Cancelled, AutoInstallService.CancelledMessage, null, log, null);
                    return null;
                }

                if (SafeFileExists(request.StartMarkerPath))
                {
                    InstallHelperRequest started = null;
                    for (var attempt = 0; attempt < 20 && started == null; attempt++)
                    {
                        started = InstallJobProtocol.ReadRequest(request.StartRequestPath);
                        if (started == null)
                        {
                            Thread.Sleep(50);
                        }
                    }

                    if (started == null)
                    {
                        log?.Write("Start marker found but the start request could not be read.");
                        Finish(request, status, InstallJobStates.Failed,
                            "The install request could not be read. Press Install to try again.", null, log, null);
                        return null;
                    }

                    if (!string.Equals(started.JobId, request.JobId, StringComparison.OrdinalIgnoreCase))
                    {
                        log?.Write("Start request job id did not match the waiting helper.");
                        Finish(request, status, InstallJobStates.Failed,
                            "The install request did not match this helper. Press Install to try again.", null, log, null);
                        return null;
                    }

                    if (string.IsNullOrWhiteSpace(started.InstallerPath) || string.IsNullOrWhiteSpace(started.InstallPath))
                    {
                        log?.Write("Start request was missing the installer or install folder.");
                        Finish(request, status, InstallJobStates.Failed,
                            "The install request was incomplete. Press Install to try again.", null, log, null);
                        return null;
                    }

                    // The waiting request owns the file locations GameDrop polls.
                    started.StatusPath = request.StatusPath;
                    if (string.IsNullOrWhiteSpace(started.CancelPath))
                    {
                        started.CancelPath = request.CancelPath;
                    }

                    if (string.IsNullOrWhiteSpace(started.HelperLogPath))
                    {
                        started.HelperLogPath = request.HelperLogPath;
                    }

                    if (string.IsNullOrWhiteSpace(started.StartRequestPath))
                    {
                        started.StartRequestPath = request.StartRequestPath;
                    }

                    if (string.IsNullOrWhiteSpace(started.StartMarkerPath))
                    {
                        started.StartMarkerPath = request.StartMarkerPath;
                    }

                    return started;
                }

                Thread.Sleep(WaitForStartPollMilliseconds);
            }
        }

        private static bool SafeFileExists(string path)
        {
            try
            {
                return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsProcessAlive(int pid)
        {
            if (pid <= 0)
            {
                return false;
            }

            try
            {
                using (var process = Process.GetProcessById(pid))
                {
                    return !process.HasExited;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        // ===== Runtime dependencies (DirectX / Visual C++ / .NET) =====

        /// <summary>
        /// Scans the installer and its folder for explicit DirectX, Visual C++
        /// or .NET Framework requirements. Returns null when the helper should
        /// carry on normally (no explicit requirements found, or everything is
        /// ready); returns an exit code when the job finished early because a
        /// required runtime failed or the user cancelled.
        /// </summary>
        private static int? RunDependencyPhase(
            InstallHelperRequest request,
            InstallHelperStatus status,
            FileLog log)
        {
            if (request == null || status == null)
            {
                return null;
            }

            List<RuntimeDependencyRequirement> requirements;
            try
            {
                var scanner = new RuntimeDependencyScanner();
                var enginePath = request.IsFitGirl ? InstallEngine.ResolveHelperEnginePath(request) : null;
                if (!string.IsNullOrWhiteSpace(enginePath) && File.Exists(enginePath))
                {
                    scanner.EngineRuntimeLabelProvider = folder => ArcUnpackRuntimeProbe.TryReadRuntimeLabels(enginePath, folder);
                }

                requirements = scanner.Scan(request.InstallerPath, request.DownloadFolder);
            }
            catch (Exception exception)
            {
                log?.Write("Runtime dependency scan failed: " + exception.Message);
                return null;
            }

            if (requirements == null || requirements.Count == 0)
            {
                // Nothing explicit was found: keep the original engine/Inno
                // runtime handling exactly as it was.
                return null;
            }

            status.Phase = InstallPhases.Dependencies;
            status.Message = "Checking required runtimes…";
            status.Activity = "Checking DirectX, Visual C++ and .NET Framework…";
            status.ProgressPercent = null;
            status.BytesWritten = 0;
            status.TotalBytes = null;
            status.SpeedBytesPerSecond = null;
            status.EtaSeconds = null;
            status.FilesInstalled = 0;
            status.UpdatedAt = DateTimeOffset.Now;
            status.Dependencies = RuntimeDependencyPlanner.Plan(
                requirements,
                new SystemDependencyProbe(),
                request.AllowVisualCpp,
                request.AllowDirectX,
                request.AllowRuntimes);
            status.DependenciesHandled = true;
            request.DependenciesHandled = true;
            WriteStatus(request, status, log);

            var labels = new List<string>();
            foreach (var requirement in requirements)
            {
                if (requirement != null && !string.IsNullOrWhiteSpace(requirement.Label))
                {
                    labels.Add(requirement.Label);
                }
            }

            log?.Write("Required runtimes detected: " + string.Join(", ", labels) + ".");

            Action onChanged = delegate
            {
                status.ElapsedSeconds = Math.Max(0, (int)(DateTimeOffset.Now - status.StartedAt).TotalSeconds);
                status.Activity = DescribeDependencyActivity(status.Dependencies);
                status.Message = BuildDependencyMessage(status.Dependencies);
                status.UpdatedAt = DateTimeOffset.Now;
                WriteStatus(request, status, log);
            };
            onChanged();

            RuntimeDependencyInstallOutcome outcome;
            try
            {
                var installer = new RuntimeDependencyInstaller();
                var cache = RuntimeDependencyInstaller.ResolveCacheDirectory(request);
                outcome = installer.Install(
                    status.Dependencies,
                    cache,
                    onChanged,
                    () => HasCancelMarker(request),
                    message => log?.Write(message));
            }
            catch (Exception exception)
            {
                log?.Write("Runtime dependency installation failed unexpectedly: " + exception.Message);
                status.Activity = "Runtime setup failed.";
                status.UpdatedAt = DateTimeOffset.Now;
                WriteStatus(request, status, log);
                return Finish(request, status, InstallJobStates.Failed,
                    "A required runtime could not be installed: " + exception.Message, null, log, null);
            }

            if (outcome.Cancelled)
            {
                return Finish(request, status, InstallJobStates.Cancelled, "Installation cancelled.", null, log, null);
            }

            if (outcome.Failed)
            {
                var detail = string.IsNullOrWhiteSpace(outcome.Error)
                    ? "A required runtime could not be installed."
                    : "A required runtime could not be installed: " + outcome.Error;
                return Finish(request, status, InstallJobStates.Failed, detail, null, log, null);
            }

            status.Activity = "Required runtimes are ready.";
            status.Message = "Starting the installer…";
            status.UpdatedAt = DateTimeOffset.Now;
            WriteStatus(request, status, log);
            return null;
        }

        private static string BuildDependencyMessage(List<RuntimeDependencyStatus> dependencies)
        {
            if (dependencies == null || dependencies.Count == 0)
            {
                return "Checking required runtimes…";
            }

            var pending = 0;
            var running = 0;
            foreach (var item in dependencies)
            {
                if (item == null)
                {
                    continue;
                }

                var state = (item.State ?? string.Empty).Trim();
                if (string.Equals(state, RuntimeDependencyStates.Pending, StringComparison.OrdinalIgnoreCase))
                {
                    pending++;
                }
                else if (string.Equals(state, RuntimeDependencyStates.Downloading, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(state, RuntimeDependencyStates.Installing, StringComparison.OrdinalIgnoreCase))
                {
                    running++;
                }
            }

            if (running > 0)
            {
                return "Installing required runtimes…";
            }

            if (pending > 0)
            {
                return "Preparing required runtimes…";
            }

            return "Checking required runtimes…";
        }

        private static string DescribeDependencyActivity(List<RuntimeDependencyStatus> dependencies)
        {
            if (dependencies == null || dependencies.Count == 0)
            {
                return null;
            }

            var pending = 0;
            foreach (var item in dependencies)
            {
                if (item == null)
                {
                    continue;
                }

                var state = (item.State ?? string.Empty).Trim();
                if (string.Equals(state, RuntimeDependencyStates.Downloading, StringComparison.OrdinalIgnoreCase))
                {
                    return item.ProgressPercent.HasValue
                        ? "Downloading " + item.Label + " (" + item.ProgressPercent.Value.ToString("0", CultureInfo.InvariantCulture) + "%)…"
                        : "Downloading " + item.Label + "…";
                }

                if (string.Equals(state, RuntimeDependencyStates.Installing, StringComparison.OrdinalIgnoreCase))
                {
                    return "Installing " + item.Label + "…";
                }

                if (string.Equals(state, RuntimeDependencyStates.Pending, StringComparison.OrdinalIgnoreCase))
                {
                    pending++;
                }
            }

            if (pending > 0)
            {
                return "Preparing " + pending + " required runtime" + (pending == 1 ? string.Empty : "s") + "…";
            }

            return "Required runtimes are ready.";
        }

        // ===== FitGirl engine path =====

        private static int RunEngineJob(
            InstallHelperRequest request,
            string enginePath,
            InstallHelperStatus status,
            FileLog log)
        {
            if (HasCancelMarker(request))
            {
                return Finish(request, status, InstallJobStates.Cancelled, "Installation cancelled.", null, log, null);
            }

            var arguments = InstallEngine.BuildInstallArguments(request);
            log.Write("Engine: " + enginePath);
            log.Write("Engine command line: " + arguments);

            var run = new EngineRun { Status = status };
            run.Clock.Start();

            var engineLog = new LineFileWriter(request.InstallerLogPath);
            engineLog.Write("===== Install started: "
                + status.StartedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                + " =====");
            engineLog.Write("[engine] " + enginePath + " " + arguments);

            Action<string> onLine = delegate(string line)
            {
                if (line == null)
                {
                    return;
                }

                var text = line.TrimEnd();
                if (text.Length == 0)
                {
                    return;
                }

                engineLog.Write(text);
                lock (run.Gate)
                {
                    ApplyEngineLineLocked(run, text);
                }
            };

            Action<IList<EngineBar>> onBars = delegate(IList<EngineBar> bars)
            {
                if (bars == null)
                {
                    return;
                }

                lock (run.Gate)
                {
                    ApplyEngineBarsLocked(run, bars);
                }
            };

            Action<int, bool> onExit = delegate(int code, bool wasCancelled)
            {
                lock (run.Gate)
                {
                    run.ExitCode = code;
                    run.ExitCancelled = wasCancelled;
                    run.Finished = true;
                }
            };

            var runner = new ProgressEngineProcess();
            string workingDirectory;
            try
            {
                workingDirectory = Path.GetDirectoryName(enginePath);
                if (string.IsNullOrWhiteSpace(workingDirectory))
                {
                    workingDirectory = AppDomain.CurrentDomain.BaseDirectory;
                }
            }
            catch (Exception)
            {
                workingDirectory = AppDomain.CurrentDomain.BaseDirectory;
            }

            bool started;
            try
            {
                started = runner.Start(enginePath, arguments, workingDirectory, onLine, onBars, onExit);
            }
            catch (Exception exception)
            {
                log.Write("The install engine could not be started: " + exception.Message);
                started = false;
            }

            if (!started)
            {
                engineLog.Write("[engine] error: could not start " + enginePath);
                engineLog.Dispose();
                return Finish(request, status, InstallJobStates.Failed,
                    "The install engine could not be started. Open the install log for details.", null, log, null);
            }

            var enginePid = runner.ProcessId;
            if (enginePid > 0)
            {
                status.InstallerPid = enginePid;
            }

            log.Write("Install engine started (PID " + enginePid
                + ", console capture: " + runner.UsedConsoleCapture + ").");
            engineLog.Write("[engine] console capture: " + runner.UsedConsoleCapture);

            var cancelRequested = false;
            var cancelFirstUtc = default(DateTime);
            var killSent = false;
            var lastWrite = DateTime.UtcNow;
            var lastPhaseLogged = status.Phase ?? InstallPhases.Starting;
            var lastWrittenPhase = status.Phase ?? InstallPhases.Starting;
            var exitCode = -1;
            var exitCancelled = false;

            try
            {
                while (true)
                {
                    bool finished;
                    int code;
                    bool wasCancelled;
                    lock (run.Gate)
                    {
                        finished = run.Finished;
                        code = run.ExitCode;
                        wasCancelled = run.ExitCancelled;
                    }

                    if (!cancelRequested && HasCancelMarker(request))
                    {
                        cancelRequested = true;
                        cancelFirstUtc = DateTime.UtcNow;
                        lock (run.Gate)
                        {
                            run.RequestCancelled = true;
                            var current = run.Status;
                            current.Phase = InstallPhases.Cancelling;
                            current.Message = "Cancelling the installation…";
                            current.Activity = "Stopping the installer…";
                            current.EtaSeconds = null;
                            current.SpeedBytesPerSecond = null;
                            current.UpdatedAt = DateTimeOffset.Now;
                        }

                        log.Write("Cancel requested; stopping the install engine and its child processes.");
                        engineLog.Write("[helper] Cancel requested.");
                        try
                        {
                            runner.RequestCancel();
                        }
                        catch (Exception)
                        {
                            // Best effort; the kill timer below tries again.
                        }
                    }

                    if (finished)
                    {
                        exitCode = code;
                        exitCancelled = wasCancelled;
                        break;
                    }

                    if (cancelRequested)
                    {
                        var cancelElapsed = (DateTime.UtcNow - cancelFirstUtc).TotalSeconds;
                        if (!killSent && cancelElapsed >= EngineCancelKillDelaySeconds)
                        {
                            killSent = true;
                            log.Write("The install engine did not stop in time; killing it now.");
                            engineLog.Write("[helper] Killing the install engine.");
                            try
                            {
                                runner.KillNow();
                            }
                            catch (Exception)
                            {
                                // Best effort only.
                            }
                        }

                        if (cancelElapsed >= EngineCancelGiveUpSeconds)
                        {
                            exitCode = -1;
                            exitCancelled = true;
                            log.Write("Giving up waiting for the install engine after cancel.");
                            break;
                        }
                    }

                    var now = DateTime.UtcNow;
                    string currentPhase;
                    lock (run.Gate)
                    {
                        currentPhase = run.Status.Phase ?? InstallPhases.Starting;
                    }

                    if (!string.Equals(currentPhase, lastWrittenPhase, StringComparison.Ordinal)
                        || (now - lastWrite).TotalMilliseconds >= EngineStatusIntervalMs)
                    {
                        lastWrite = now;
                        WriteEngineStatus(request, run, log, ref lastPhaseLogged, cancelRequested);
                        lastWrittenPhase = currentPhase;
                    }

                    Thread.Sleep(80);
                }

                if (cancelRequested)
                {
                    exitCancelled = true;
                }

                if (exitCancelled || HasCancelMarker(request))
                {
                    return Finish(request, status, InstallJobStates.Cancelled,
                        "Installation cancelled.", exitCode, log, null);
                }

                if (exitCode == 0)
                {
                    return Finish(request, status, InstallJobStates.Succeeded,
                        "Installation finished successfully.", exitCode, log, null);
                }

                if (exitCode == 2)
                {
                    return Finish(request, status, InstallJobStates.Failed,
                        "The installation finished with problems (exit code 2). Check the log for details.",
                        exitCode, log, null);
                }

                return Finish(request, status, InstallJobStates.Failed,
                    "The install engine stopped with error code " + exitCode + ". Open the install log for details.",
                    exitCode, log, null);
            }
            finally
            {
                engineLog.Dispose();
            }
        }

        private static void ApplyEngineLineLocked(EngineRun run, string line)
        {
            var match = PhaseRegex.Match(line);
            if (!match.Success)
            {
                return;
            }

            var phase = match.Groups[1].Value.Trim();
            var status = run.Status;
            if (string.Equals(phase, "Installing", StringComparison.OrdinalIgnoreCase))
            {
                run.CurrentPhase = "Installing";
                status.Phase = InstallPhases.Installing;
                status.Message = "Installing files…";
                if (string.IsNullOrWhiteSpace(status.Activity)
                    || status.Activity.StartsWith("Waiting", StringComparison.OrdinalIgnoreCase))
                {
                    status.Activity = "Extracting game files…";
                }
            }
            else if (string.Equals(phase, "Checking files", StringComparison.OrdinalIgnoreCase))
            {
                run.CurrentPhase = "Checking files";
                ApplyCompletedExtraction(run, status);
                status.Phase = InstallPhases.Checking;
                status.ProgressPercent = Math.Max(status.ProgressPercent ?? 0d, 98.5d);
                status.EtaSeconds = null;
                status.SpeedBytesPerSecond = null;
                status.Message = "Checking installed files…";
                status.Activity = "Checking installed files…";
            }
            else if (string.Equals(phase, "Installing runtimes", StringComparison.OrdinalIgnoreCase))
            {
                run.CurrentPhase = "Installing runtimes";
                ApplyCompletedExtraction(run, status);
                status.Phase = InstallPhases.Runtimes;
                status.ProgressPercent = Math.Max(status.ProgressPercent ?? 0d, 99.0d);
                status.EtaSeconds = null;
                status.SpeedBytesPerSecond = null;
                status.Message = "Installing runtimes…";
                status.Activity = "Installing runtimes…";
            }
            else if (string.Equals(phase, "Done", StringComparison.OrdinalIgnoreCase))
            {
                run.CurrentPhase = "Done";
                ApplyCompletedExtraction(run, status);
                status.Phase = InstallPhases.Finalizing;
                status.ProgressPercent = 100d;
                status.EtaSeconds = null;
                status.SpeedBytesPerSecond = null;
                status.Message = "Finishing up…";
                status.Activity = "Finishing up…";
            }
            else if (string.Equals(phase, "Cancelled", StringComparison.OrdinalIgnoreCase))
            {
                run.CurrentPhase = "Cancelled";
                status.Phase = InstallPhases.Cancelling;
                status.EtaSeconds = null;
                status.SpeedBytesPerSecond = null;
                status.Message = "Cancelling the installation…";
                status.Activity = "Stopping the installer…";
            }
            else
            {
                // An unknown phase still means the engine is working on the
                // installation; keep the installing phase and show its name.
                run.CurrentPhase = phase;
                if (string.IsNullOrEmpty(status.Phase) || status.Phase == InstallPhases.Starting)
                {
                    status.Phase = InstallPhases.Installing;
                }

                status.Activity = EngineHelpers.Shorten(phase, 60);
            }
        }

        private static void ApplyCompletedExtraction(EngineRun run, InstallHelperStatus status)
        {
            if (run == null || status == null)
            {
                return;
            }

            InstallProgress progress;
            try
            {
                progress = run.Tracker.CompleteExtraction();
            }
            catch (Exception)
            {
                return;
            }

            if (progress == null || !progress.HasProgress)
            {
                return;
            }

            status.BytesWritten = progress.ExtractionDone;
            status.TotalBytes = progress.TotalBytes;
        }

        private static void ApplyEngineBarsLocked(EngineRun run, IList<EngineBar> bars)
        {
            if (run.CurrentPhase.Length > 0 && run.CurrentPhase != "Installing")
            {
                return;
            }

            var progress = run.Tracker.Update(bars, run.Clock.Elapsed.TotalSeconds);
            if (progress == null || !progress.HasProgress)
            {
                return;
            }

            if (run.CurrentPhase.Length == 0)
            {
                run.CurrentPhase = "Installing";
            }

            var status = run.Status;
            status.Phase = InstallPhases.Installing;
            status.Message = "Installing files…";

            // Exact extracted-byte percentage, capped just below 100 until the
            // final Done phase so 100% always means the install really finished.
            var percent = Math.Min(98.5d, Math.Max(0d, progress.Percent));
            if (!status.ProgressPercent.HasValue || percent > status.ProgressPercent.Value)
            {
                status.ProgressPercent = percent;
            }

            status.BytesWritten = progress.ExtractionDone;
            status.TotalBytes = progress.TotalBytes;
            if (progress.SpeedBytesPerSec > 0d)
            {
                status.SpeedBytesPerSecond = progress.SpeedBytesPerSec;
                if (progress.RemainingBytes > 0)
                {
                    var eta = Math.Ceiling(progress.RemainingBytes / progress.SpeedBytesPerSec);
                    if (double.IsNaN(eta) || eta < 0d)
                    {
                        status.EtaSeconds = null;
                    }
                    else if (eta > int.MaxValue)
                    {
                        status.EtaSeconds = int.MaxValue;
                    }
                    else
                    {
                        status.EtaSeconds = (int)eta;
                    }
                }
                else
                {
                    status.EtaSeconds = null;
                }
            }
            else
            {
                status.SpeedBytesPerSecond = null;
                status.EtaSeconds = null;
            }

            status.Activity = !string.IsNullOrEmpty(progress.JobLabel)
                ? "Extracting " + EngineHelpers.Shorten(progress.JobLabel, 60)
                : "Extracting game files…";
        }

        private static void WriteEngineStatus(
            InstallHelperRequest request,
            EngineRun run,
            FileLog log,
            ref string lastLoggedPhase,
            bool cancelRequested)
        {
            lock (run.Gate)
            {
                var status = run.Status;
                if (cancelRequested)
                {
                    status.Phase = InstallPhases.Cancelling;
                    status.Message = "Cancelling the installation…";
                    status.Activity = "Stopping the installer…";
                    status.EtaSeconds = null;
                    status.SpeedBytesPerSecond = null;
                }

                status.UpdatedAt = DateTimeOffset.Now;
                var elapsed = (status.UpdatedAt - status.StartedAt).TotalSeconds;
                status.ElapsedSeconds = elapsed <= 0d ? 0 : (int)Math.Min(int.MaxValue, elapsed);

                var phase = status.Phase ?? InstallPhases.Starting;
                if (!string.Equals(lastLoggedPhase, phase, StringComparison.Ordinal))
                {
                    lastLoggedPhase = phase;
                    log.Write("Phase " + phase + ": " + status.Message + " | " + status.Activity
                        + (status.ProgressPercent.HasValue
                            ? " | " + status.ProgressPercent.Value.ToString("0.0", CultureInfo.InvariantCulture) + "%"
                            : string.Empty)
                        + (status.EtaSeconds.HasValue ? " | ETA " + status.EtaSeconds.Value + "s" : string.Empty));
                }

                WriteStatus(request, status, log);
            }
        }

        // ===== Inno Setup fallback path =====

        private static int RunInnoJob(InstallHelperRequest request, InstallHelperStatus status, FileLog log)
        {
            if (HasCancelMarker(request))
            {
                return Finish(request, status, InstallJobStates.Cancelled, "Installation cancelled.", null, log, null);
            }

            var monitor = new InstallProgressMonitor(
                request.InstallerLogPath,
                request.InstallPath,
                request.IsFitGirl);

            monitor.Start(status.StartedAt);
            ApplyProgress(status, monitor, true);
            status.UpdatedAt = DateTimeOffset.Now;
            WriteStatus(request, status, log);

            var arguments = BuildInstallerArguments(request);
            log.Write("Installer arguments: " + arguments);

            var startInfo = new ProcessStartInfo
            {
                FileName = request.InstallerPath,
                Arguments = arguments,
                WorkingDirectory = Path.GetDirectoryName(request.InstallerPath),
                UseShellExecute = false,
                CreateNoWindow = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            Process root;
            try
            {
                root = Process.Start(startInfo);
            }
            catch (Exception exception)
            {
                log.Write("The installer could not be started: " + exception);
                return Finish(request, status, InstallJobStates.Failed,
                    "The installer could not be started: " + exception.Message, null, log, monitor);
            }

            if (root == null)
            {
                return Finish(request, status, InstallJobStates.Failed, "The installer did not start.", null, log, monitor);
            }

            status.InstallerPid = root.Id;
            monitor.Sample();
            ApplyProgress(status, monitor, true);
            status.UpdatedAt = DateTimeOffset.Now;
            WriteStatus(request, status, log);
            log.Write("Installer root process started: PID " + root.Id + ".");

            var tracker = new ChildProcessTracker(root.Id, request.InstallerPath);
            var cancelState = new InnoCancelState();
            var lastHeartbeat = DateTime.UtcNow;
            var lastDiscovery = DateTime.MinValue;
            var lastLoggedPhase = status.Phase ?? InstallPhases.Starting;

            // Follow the launcher while it is alive. FitGirl's setup.exe
            // unpacks setup.tmp and may exit quickly, so descendants have
            // to be captured as they appear.
            while (!SafeHasExited(root))
            {
                if ((DateTime.UtcNow - lastDiscovery).TotalMilliseconds >= PollMilliseconds)
                {
                    lastDiscovery = DateTime.UtcNow;
                    tracker.Discover();
                    HandleInnoCancel(request, status, tracker, root, log, cancelState);
                    WriteHeartbeatIfDue(request, status, log, monitor, ref lastHeartbeat, ref lastLoggedPhase, cancelState.Requested);
                }

                if (cancelState.Requested
                    && (DateTime.UtcNow - cancelState.FirstSeenUtc).TotalSeconds >= InnoCancelGiveUpSeconds)
                {
                    log.Write("The installer did not exit after cancel; continuing with cleanup.");
                    break;
                }

                Thread.Sleep(100);
            }

            var rootExited = SafeHasExited(root);
            var rootExit = rootExited ? SafeExitCode(root) : -1;
            tracker.MarkRootExited();
            log.Write("Installer root process exited with code " + rootExit + ".");
            tracker.Discover();
            HandleInnoCancel(request, status, tracker, root, log, cancelState);

            // Inno's setup.tmp (and sometimes the redistributable helpers)
            // can outlive the launcher. Give the system a short discovery
            // window, then wait until every related process has exited and
            // the list stays empty for a few rounds.
            var emptyRounds = 0;
            var hardDeadline = cancelState.Requested
                ? cancelState.FirstSeenUtc.AddSeconds(InnoCancelGiveUpSeconds)
                : DateTime.MaxValue;
            while (true)
            {
                if ((DateTime.UtcNow - lastDiscovery).TotalMilliseconds >= PollMilliseconds)
                {
                    lastDiscovery = DateTime.UtcNow;
                    tracker.Discover();
                    HandleInnoCancel(request, status, tracker, root, log, cancelState);
                    WriteHeartbeatIfDue(request, status, log, monitor, ref lastHeartbeat, ref lastLoggedPhase, cancelState.Requested);
                }

                var alive = tracker.AliveCount;
                if (alive > 0)
                {
                    emptyRounds = 0;
                }
                else
                {
                    var discovering = tracker.DiscoveryWindowOpen;
                    if (discovering)
                    {
                        emptyRounds = 0;
                    }
                    else
                    {
                        emptyRounds++;
                        if (emptyRounds >= 8)
                        {
                            break;
                        }
                    }
                }

                if (cancelState.Requested && DateTime.UtcNow >= hardDeadline)
                {
                    log.Write("Some installer processes are still running after cancel; giving up cleanup.");
                    break;
                }

                Thread.Sleep(150);
            }

            var childExit = tracker.LastRelevantExitCode;
            log.Write("All related installer processes have exited. Root code: "
                + rootExit + ", last child code: " + (childExit.HasValue ? childExit.Value.ToString(CultureInfo.InvariantCulture) : "none")
                + ", observed children: " + tracker.ObservedCount + ".");

            var effectiveExit = rootExit;
            if (effectiveExit == 0 && childExit.HasValue)
            {
                effectiveExit = childExit.Value;
            }

            if (cancelState.Requested || HasCancelMarker(request) || rootExit == 1 || rootExit == 5)
            {
                return Finish(request, status, InstallJobStates.Cancelled,
                    "Installation cancelled.", effectiveExit, log, monitor);
            }

            if (effectiveExit == 0)
            {
                return Finish(request, status, InstallJobStates.Succeeded,
                    "Installation finished successfully.", effectiveExit, log, monitor);
            }

            if (effectiveExit == 1 || effectiveExit == 5)
            {
                return Finish(request, status, InstallJobStates.Cancelled,
                    "Installation cancelled.", effectiveExit, log, monitor);
            }

            return Finish(request, status, InstallJobStates.Failed,
                "The installer stopped with error code " + effectiveExit + ".", effectiveExit, log, monitor);
        }

        private static void HandleInnoCancel(
            InstallHelperRequest request,
            InstallHelperStatus status,
            ChildProcessTracker tracker,
            Process root,
            FileLog log,
            InnoCancelState state)
        {
            if (!state.Requested)
            {
                if (!HasCancelMarker(request))
                {
                    return;
                }

                state.Requested = true;
                state.FirstSeenUtc = DateTime.UtcNow;
                log.Write("Cancel requested; stopping the installer and its helper processes.");
                tracker.Discover();
                status.Phase = InstallPhases.Cancelling;
                status.Message = "Cancelling the installation…";
                status.Activity = "Stopping the installer…";
                status.EtaSeconds = null;
                status.SpeedBytesPerSecond = null;
                status.UpdatedAt = DateTimeOffset.Now;
                WriteStatus(request, status, log);
                KillInnoProcesses(tracker, root, state);
                return;
            }

            if ((DateTime.UtcNow - state.LastKillUtc).TotalSeconds >= InnoCancelKillRetrySeconds
                && (tracker.AliveCount > 0 || (root != null && !SafeHasExited(root))))
            {
                tracker.Discover();
                KillInnoProcesses(tracker, root, state);
            }
        }

        private static void KillInnoProcesses(ChildProcessTracker tracker, Process root, InnoCancelState state)
        {
            state.LastKillUtc = DateTime.UtcNow;
            try
            {
                tracker.KillAll();
            }
            catch (Exception)
            {
                // Best effort only.
            }

            try
            {
                if (root != null && !SafeHasExited(root))
                {
                    InstallEngine.TaskKillTree(root.Id, 3000);
                    try
                    {
                        root.Kill();
                    }
                    catch (Exception)
                    {
                        // The tree kill above usually wins.
                    }
                }
            }
            catch (Exception)
            {
                // Best effort only.
            }
        }

        public static string BuildInstallerArguments(InstallHelperRequest request)
        {
            var builder = new StringBuilder();
            builder.Append("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-");
            builder.Append(" /DIR=\"").Append(request.InstallPath.Trim().TrimEnd('\\')).Append('"');

            if (!string.IsNullOrWhiteSpace(request.InstallerLogPath))
            {
                builder.Append(" /LOG=\"").Append(request.InstallerLogPath.Trim()).Append('"');
            }

            if (request.IsFitGirl && request.ModernComponents && !request.DependenciesHandled)
            {
                var components = new List<string>(2);
                if (request.AllowDirectX)
                {
                    components.Add("directx");
                }

                if (request.AllowVisualCpp)
                {
                    components.Add("microsoft");
                }

                builder.Append(" /COMPONENTS=\"").Append(string.Join(",", components)).Append('"');
            }

            return builder.ToString();
        }

        // ===== Shared helpers =====

        private static bool HasCancelMarker(InstallHelperRequest request)
        {
            try
            {
                return request != null
                    && !string.IsNullOrWhiteSpace(request.CancelPath)
                    && File.Exists(request.CancelPath);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static int Finish(
            InstallHelperRequest request,
            InstallHelperStatus status,
            string state,
            string message,
            int? exitCode,
            FileLog log,
            InstallProgressMonitor monitor = null)
        {
            if (monitor != null && state != InstallJobStates.Cancelled)
            {
                try
                {
                    monitor.Sample();
                    ApplyProgress(status, monitor, true);
                }
                catch (Exception)
                {
                    // Progress sampling is best effort; the terminal state still wins.
                }
            }

            if (state == InstallJobStates.Succeeded)
            {
                status.Phase = InstallPhases.Finalizing;
                status.ProgressPercent = 100d;
                status.Activity = "Finishing up…";
            }
            else if (state == InstallJobStates.Cancelled)
            {
                status.Phase = InstallPhases.Cancelling;
                status.Activity = "Stopped.";
            }

            status.EtaSeconds = null;
            status.SpeedBytesPerSecond = null;
            status.State = state;
            status.Message = message;
            status.ExitCode = exitCode;
            status.FinishedAt = DateTimeOffset.Now;
            status.UpdatedAt = DateTimeOffset.Now;
            WriteStatus(request, status, log);
            log?.Write("Finished: " + state + " — " + message + " (exit "
                + (exitCode.HasValue ? exitCode.Value.ToString(CultureInfo.InvariantCulture) : "n/a") + ")");
            return 0;
        }

        private static void ApplyProgress(
            InstallHelperStatus status,
            InstallProgressMonitor monitor,
            bool includeMessage)
        {
            if (status == null || monitor == null)
            {
                return;
            }

            status.Phase = monitor.Phase;
            if (includeMessage && !string.IsNullOrWhiteSpace(monitor.Message))
            {
                status.Message = monitor.Message;
            }

            status.Activity = monitor.Activity;
            status.ProgressPercent = monitor.ProgressPercent;
            status.BytesWritten = monitor.BytesWritten;
            status.TotalBytes = monitor.TotalBytes;
            status.SpeedBytesPerSecond = monitor.SpeedBytesPerSecond;
            status.EtaSeconds = monitor.EtaSeconds;
            status.FilesInstalled = monitor.FilesInstalled;
            status.ElapsedSeconds = monitor.ElapsedSeconds;
        }

        private static void WriteHeartbeatIfDue(
            InstallHelperRequest request,
            InstallHelperStatus status,
            FileLog log,
            InstallProgressMonitor monitor,
            ref DateTime lastHeartbeatUtc,
            ref string lastLoggedPhase,
            bool cancelRequested)
        {
            var now = DateTime.UtcNow;
            if ((now - lastHeartbeatUtc).TotalMilliseconds < HeartbeatIntervalMs)
            {
                return;
            }

            lastHeartbeatUtc = now;
            if (monitor != null)
            {
                monitor.Sample();
                ApplyProgress(status, monitor, true);
            }

            if (cancelRequested)
            {
                status.Phase = InstallPhases.Cancelling;
                status.Message = "Cancelling the installation…";
                status.Activity = "Stopping the installer…";
                status.EtaSeconds = null;
                status.SpeedBytesPerSecond = null;
            }

            var loggedPhase = cancelRequested
                ? InstallPhases.Cancelling
                : (monitor != null ? monitor.Phase : status.Phase);
            if (monitor != null && !string.Equals(lastLoggedPhase, loggedPhase, StringComparison.Ordinal))
            {
                lastLoggedPhase = loggedPhase;
                log?.Write("Phase " + loggedPhase + ": " + status.Message
                    + " | " + status.Activity
                    + " | " + monitor.BytesWritten + " bytes, "
                    + monitor.FilesInstalled + " files, "
                    + monitor.ElapsedSeconds + "s elapsed");
            }

            status.UpdatedAt = DateTimeOffset.Now;
            WriteStatus(request, status, log);
        }

        private static void WriteStatus(InstallHelperRequest request, InstallHelperStatus status, FileLog log)
        {
            try
            {
                InstallJobProtocol.WriteStatus(request.StatusPath, status);
            }
            catch (Exception exception)
            {
                try
                {
                    log?.Write("Could not write the status file: " + exception.Message);
                }
                catch
                {
                    // Best effort only.
                }
            }
        }

        private static bool SafeHasExited(Process process)
        {
            try
            {
                return process.HasExited;
            }
            catch (Exception)
            {
                return true;
            }
        }

        private static int SafeExitCode(Process process)
        {
            try
            {
                return process.ExitCode;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        private sealed class EngineRun
        {
            public readonly object Gate = new object();
            public InstallHelperStatus Status;
            public readonly InstallProgressTracker Tracker = new InstallProgressTracker();
            public readonly Stopwatch Clock = new Stopwatch();
            public string CurrentPhase = string.Empty;
            public int ExitCode = -1;
            public bool ExitCancelled;
            public bool Finished;
            public bool RequestCancelled;
        }

        private sealed class InnoCancelState
        {
            public bool Requested;
            public DateTime FirstSeenUtc;
            public DateTime LastKillUtc;
        }

        private sealed class FileLog
        {
            private readonly string _path;
            private readonly object _gate = new object();

            public FileLog(string path)
            {
                _path = path;
            }

            public void Write(string message)
            {
                if (string.IsNullOrWhiteSpace(_path))
                {
                    return;
                }

                try
                {
                    lock (_gate)
                    {
                        var directory = Path.GetDirectoryName(_path);
                        if (!string.IsNullOrWhiteSpace(directory))
                        {
                            Directory.CreateDirectory(directory);
                        }

                        File.AppendAllText(
                            _path,
                            DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message + Environment.NewLine,
                            new UTF8Encoding(false));
                    }
                }
                catch (Exception)
                {
                    // Logging must never abort an installation.
                }
            }
        }

        /// <summary>
        /// Append-only writer for the engine output shown by "Open log".
        /// </summary>
        private sealed class LineFileWriter : IDisposable
        {
            private readonly string _path;
            private readonly object _gate = new object();
            private StreamWriter _writer;
            private bool _failed;

            public LineFileWriter(string path)
            {
                _path = string.IsNullOrWhiteSpace(path) ? null : path.Trim();
            }

            public void Write(string line)
            {
                if (_path == null || _failed)
                {
                    return;
                }

                lock (_gate)
                {
                    if (_failed)
                    {
                        return;
                    }

                    try
                    {
                        if (_writer == null)
                        {
                            var directory = Path.GetDirectoryName(_path);
                            if (!string.IsNullOrWhiteSpace(directory))
                            {
                                Directory.CreateDirectory(directory);
                            }

                            var stream = new FileStream(
                                _path,
                                FileMode.Append,
                                FileAccess.Write,
                                FileShare.ReadWrite | FileShare.Delete);
                            _writer = new StreamWriter(stream, new UTF8Encoding(false));
                            _writer.AutoFlush = true;
                        }

                        _writer.WriteLine(line);
                    }
                    catch (Exception)
                    {
                        _failed = true;
                    }
                }
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    if (_writer == null)
                    {
                        return;
                    }

                    try
                    {
                        _writer.Dispose();
                    }
                    catch (Exception)
                    {
                        // Best effort only.
                    }

                    _writer = null;
                }
            }
        }

        /// <summary>
        /// Finds processes that belong to the installer: descendants of the
        /// launcher, anything running from the installer folder, and anything
        /// running from Inno's %TEMP%\is-* working folders.
        /// </summary>
        private sealed class ChildProcessTracker
        {
            private const int DiscoveryWindowSeconds = 4;
            private readonly int _rootPid;
            private readonly string _installerDirectory;
            private readonly string _tempPrefix;
            private readonly Dictionary<int, Process> _tracked = new Dictionary<int, Process>();
            private readonly HashSet<int> _trackedIds = new HashSet<int>();
            private DateTime _rootExitUtc;
            private int _observedCount;

            public ChildProcessTracker(int rootPid)
            {
                _rootPid = rootPid;
                _trackedIds.Add(rootPid);
            }

            public ChildProcessTracker(int rootPid, string installerPath)
                : this(rootPid)
            {
                try
                {
                    _installerDirectory = Path.GetDirectoryName(Path.GetFullPath(installerPath))
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        + Path.DirectorySeparatorChar;
                }
                catch (Exception)
                {
                    _installerDirectory = null;
                }

                try
                {
                    var temp = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    _tempPrefix = temp + Path.DirectorySeparatorChar + "is-";
                }
                catch (Exception)
                {
                    _tempPrefix = null;
                }
            }

            public int AliveCount
            {
                get { return _tracked.Values.Count(IsAlive); }
            }

            public int ObservedCount
            {
                get { return _observedCount; }
            }

            public bool DiscoveryWindowOpen
            {
                get
                {
                    return _rootExitUtc == default(DateTime)
                        || (DateTime.UtcNow - _rootExitUtc).TotalSeconds < DiscoveryWindowSeconds;
                }
            }

            public int? LastRelevantExitCode { get; private set; }

            public void MarkRootExited()
            {
                if (_rootExitUtc == default(DateTime))
                {
                    _rootExitUtc = DateTime.UtcNow;
                }
            }

            /// <summary>
            /// Stops the launcher and every process discovered for it. Used
            /// when the user cancels an Inno Setup installation.
            /// </summary>
            public void KillAll()
            {
                var pids = new HashSet<int>();
                if (_rootPid > 0)
                {
                    pids.Add(_rootPid);
                }

                foreach (var pid in _tracked.Keys)
                {
                    pids.Add(pid);
                }

                foreach (var pid in pids)
                {
                    if (pid > 0 && pid != Process.GetCurrentProcess().Id)
                    {
                        InstallEngine.TaskKillTree(pid, 2000);
                    }
                }

                foreach (var pid in pids)
                {
                    if (pid <= 0 || pid == Process.GetCurrentProcess().Id)
                    {
                        continue;
                    }

                    try
                    {
                        using (var process = Process.GetProcessById(pid))
                        {
                            if (process != null && !SafeHasExited(process))
                            {
                                try
                                {
                                    process.Kill();
                                }
                                catch (Exception)
                                {
                                    // The tree kill above usually wins.
                                }
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // The process is already gone.
                    }
                }
            }

            public void Discover()
            {
                if (_rootExitUtc == default(DateTime) && !IsAlivePid(_rootPid))
                {
                    _rootExitUtc = DateTime.UtcNow;
                }

                // Reap processes which exited.
                foreach (var pair in _tracked.ToList())
                {
                    if (!IsAlive(pair.Value))
                    {
                        TryRecordExitCode(pair.Value);
                        _tracked.Remove(pair.Key);
                    }
                }

                var snapshot = Snapshot();
                var parentIds = new HashSet<int>(_tracked.Keys);
                if (_rootExitUtc == default(DateTime) || (DateTime.UtcNow - _rootExitUtc).TotalSeconds < DiscoveryWindowSeconds)
                {
                    parentIds.Add(_rootPid);
                }

                foreach (var entry in snapshot)
                {
                    if (entry.ProcessId == Process.GetCurrentProcess().Id)
                    {
                        continue;
                    }

                    if (_tracked.ContainsKey(entry.ProcessId))
                    {
                        continue;
                    }

                    var isChild = parentIds.Contains(entry.ParentProcessId);
                    var isRelated = isChild || IsInInstallerArea(entry.ProcessId);
                    if (!isRelated)
                    {
                        continue;
                    }

                    // Never pick up an unrelated already-running process that
                    // merely happens to live in the same folder: require either
                    // a parent relationship or an Inno temp-folder executable.
                    if (!isChild && !IsInInnoTemp(entry.ProcessId))
                    {
                        continue;
                    }

                    try
                    {
                        var process = Process.GetProcessById(entry.ProcessId);
                        if (process != null && !SafeHasExited(process))
                        {
                            _tracked[entry.ProcessId] = process;
                            _trackedIds.Add(entry.ProcessId);
                            _observedCount++;
                        }
                    }
                    catch (Exception)
                    {
                        // The process may have already exited.
                    }
                }
            }

            private bool IsInInstallerArea(int pid)
            {
                var path = TryGetPath(pid);
                if (string.IsNullOrWhiteSpace(path))
                {
                    return false;
                }

                if (!string.IsNullOrEmpty(_installerDirectory)
                    && path.StartsWith(_installerDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                return IsInnoTempPath(path);
            }

            private bool IsInInnoTemp(int pid)
            {
                return IsInnoTempPath(TryGetPath(pid));
            }

            private bool IsInnoTempPath(string path)
            {
                return !string.IsNullOrEmpty(_tempPrefix)
                    && !string.IsNullOrEmpty(path)
                    && path.StartsWith(_tempPrefix, StringComparison.OrdinalIgnoreCase);
            }

            private static string TryGetPath(int pid)
            {
                try
                {
                    using (var process = Process.GetProcessById(pid))
                    {
                        try
                        {
                            return process.MainModule != null ? process.MainModule.FileName : null;
                        }
                        catch (Exception)
                        {
                            return null;
                        }
                    }
                }
                catch (Exception)
                {
                    return null;
                }
            }

            private bool IsAlivePid(int pid)
            {
                try
                {
                    using (var process = Process.GetProcessById(pid))
                    {
                        return !process.HasExited;
                    }
                }
                catch (Exception)
                {
                    return false;
                }
            }

            private static bool IsAlive(Process process)
            {
                try
                {
                    return process != null && !process.HasExited;
                }
                catch (Exception)
                {
                    return false;
                }
            }

            private void TryRecordExitCode(Process process)
            {
                try
                {
                    if (process != null && process.HasExited)
                    {
                        LastRelevantExitCode = process.ExitCode;
                    }
                }
                catch (Exception)
                {
                    // Exit code is unavailable for some processes.
                }
            }

            private static List<ProcessEntry> Snapshot()
            {
                var result = new List<ProcessEntry>();
                IntPtr snapshot = IntPtr.Zero;
                try
                {
                    snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
                    if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
                    {
                        return result;
                    }

                    var entry = new ProcessEntry32
                    {
                        Size = (uint)Marshal.SizeOf(typeof(ProcessEntry32))
                    };
                    if (!Process32First(snapshot, ref entry))
                    {
                        return result;
                    }

                    do
                    {
                        result.Add(new ProcessEntry
                        {
                            ProcessId = (int)entry.ProcessId,
                            ParentProcessId = (int)entry.ParentProcessId,
                            ExeFile = entry.ExeFile
                        });
                    }
                    while (Process32Next(snapshot, ref entry));
                }
                catch (Exception)
                {
                    // Enumeration is best effort; a failed pass is retried.
                }
                finally
                {
                    if (snapshot != IntPtr.Zero && snapshot != new IntPtr(-1))
                    {
                        CloseHandle(snapshot);
                    }
                }

                return result;
            }

            private struct ProcessEntry
            {
                public int ProcessId;
                public int ParentProcessId;
                public string ExeFile;
            }

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct ProcessEntry32
            {
                public uint Size;
                public uint UsageCount;
                public uint ProcessId;
                public IntPtr DefaultHeapId;
                public uint ModuleId;
                public uint Threads;
                public uint ParentProcessId;
                public int BasePriority;
                public uint Flags;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
                public string ExeFile;
            }

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool CloseHandle(IntPtr handle);
        }
    }
}
