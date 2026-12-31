using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using GameDrop.App.Infrastructure;

namespace GameDrop.App.Services
{
    public sealed class InstallJobUpdate : EventArgs
    {
        public string JobId { get; set; }
        public string State { get; set; }
        public bool IsTerminal { get; set; }
        public string Message { get; set; }
        public string Phase { get; set; }
        public string Activity { get; set; }
        public double? ProgressPercent { get; set; }
        public long BytesWritten { get; set; }
        public long? TotalBytes { get; set; }
        public double? SpeedBytesPerSecond { get; set; }
        public int? EtaSeconds { get; set; }
        public int FilesInstalled { get; set; }
        public int ElapsedSeconds { get; set; }
        public int? ExitCode { get; set; }
        public string InstallerLogPath { get; set; }
        public string HelperLogPath { get; set; }
        public List<RuntimeDependencyStatus> Dependencies { get; set; }
        public bool DependenciesHandled { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    public sealed class AutoInstallStartResult
    {
        public bool Started { get; set; }
        public string JobId { get; set; }
        public bool UacCancelled { get; set; }
        public string Error { get; set; }
        public InstallJobUpdate Update { get; set; }
    }

    /// <summary>
    /// Starts the elevated install helper and follows its status file. The
    /// helper is launched once with the "runas" verb, which is the normal
    /// Windows consent prompt; GameDrop never tries to bypass it. Cancelling
    /// writes a marker file the helper polls to stop the installer and its
    /// child processes.
    /// </summary>
    public sealed class AutoInstallService : IDisposable
    {
        public const string UacCancelledMessage =
            "Administrator permission was not granted. Press Install to try again.";

        public const string CancellingMessage = "Cancelling the installation…";
        public const string CancelledMessage = "Installation cancelled.";
        private const string CancellingActivity = "Stopping the installer…";

        private const int ErrorCancelled = 1223;
        private const int PollMilliseconds = 400;

        private readonly string _installsDirectory;
        private readonly string _logsDirectory;
        private readonly string _engineCacheDirectory;
        private readonly IAppLogger _logger;
        private readonly object _gate = new object();
        private readonly Dictionary<string, ActiveJob> _jobs =
            new Dictionary<string, ActiveJob>(StringComparer.OrdinalIgnoreCase);
        private Timer _timer;
        private bool _disposed;

        public AutoInstallService(
            string installsDirectory,
            string logsDirectory,
            IAppLogger logger,
            string engineCacheDirectory = null)
        {
            if (string.IsNullOrWhiteSpace(installsDirectory))
            {
                throw new ArgumentException("An installs directory is required.", nameof(installsDirectory));
            }

            if (string.IsNullOrWhiteSpace(logsDirectory))
            {
                throw new ArgumentException("A logs directory is required.", nameof(logsDirectory));
            }

            _installsDirectory = Path.GetFullPath(installsDirectory);
            _logsDirectory = Path.GetFullPath(logsDirectory);
            _logger = logger ?? NullAppLogger.Instance;
            _engineCacheDirectory = ResolveEngineCacheDirectory(_installsDirectory, engineCacheDirectory);
        }

        /// <summary>
        /// Test seam for the helper process launch. Production leaves this
        /// null so <see cref="Process.Start(ProcessStartInfo)"/> uses the
        /// "runas" verb and shows the normal Windows UAC consent prompt.
        /// </summary>
        public Func<ProcessStartInfo, Process> HelperProcessStarter { get; set; }

        public event EventHandler<InstallJobUpdate> JobUpdated;

        public AutoInstallStartResult BeginJob(DownloadedItemRecord record, InstallOptions options)
        {
            if (record == null)
            {
                throw new ArgumentNullException(nameof(record));
            }

            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            if (!options.UacAcknowledged)
            {
                return new AutoInstallStartResult
                {
                    Started = false,
                    UacCancelled = true,
                    Error = UacCancelledMessage
                };
            }

            if (string.IsNullOrWhiteSpace(record.InstallerPath) || !File.Exists(record.InstallerPath))
            {
                return new AutoInstallStartResult
                {
                    Started = false,
                    Error = "The installer file is no longer in the download folder."
                };
            }

            string normalizedPath;
            string pathError;
            if (!InstallPathHelper.TryNormalize(options.InstallPath, out normalizedPath, out pathError))
            {
                return new AutoInstallStartResult
                {
                    Started = false,
                    Error = pathError
                };
            }

            if (InstallPathHelper.IsSameOrInside(normalizedPath, record.SavePath))
            {
                return new AutoInstallStartResult
                {
                    Started = false,
                    Error = "Choose an install folder outside the download folder."
                };
            }

            var jobId = InstallJobProtocol.NewJobId();
            var requestPath = InstallJobProtocol.RequestPath(_installsDirectory, jobId);
            var statusPath = InstallJobProtocol.StatusPath(_installsDirectory, jobId);
            var cancelPath = InstallJobProtocol.CancelPath(_installsDirectory, jobId);
            var helperLogPath = Path.Combine(_logsDirectory, "install-" + jobId + ".log");
            var installerLogPath = Path.Combine(_logsDirectory, "installer-" + jobId + ".log");
            var request = CreateRequest(record, options, jobId, normalizedPath, statusPath, helperLogPath, installerLogPath, cancelPath);

            Process helper;
            AutoInstallStartResult failure;
            if (!TryLaunchHelper(jobId, requestPath, request, new[] { statusPath, cancelPath }, out helper, out failure))
            {
                return failure;
            }

            var now = DateTimeOffset.Now;
            var job = new ActiveJob
            {
                JobId = jobId,
                RequestPath = requestPath,
                StatusPath = statusPath,
                CancelPath = cancelPath,
                HelperProcess = helper,
                HelperPid = SafePid(helper),
                InstallerLogPath = installerLogPath,
                HelperLogPath = helperLogPath,
                StartedAt = now,
                LastChangeUtc = DateTime.UtcNow
            };
            job.LastUpdate = new InstallJobUpdate
            {
                JobId = jobId,
                State = InstallJobStates.Running,
                IsTerminal = false,
                Message = "Starting the installer…",
                Phase = InstallPhases.Starting,
                Activity = "Waiting for administrator permission…",
                InstallerLogPath = installerLogPath,
                HelperLogPath = helperLogPath,
                UpdatedAt = now
            };

            lock (_gate)
            {
                if (_disposed)
                {
                    return new AutoInstallStartResult
                    {
                        JobId = jobId,
                        Started = false,
                        Error = "GameDrop is shutting down."
                    };
                }

                _jobs[jobId] = job;
                EnsureTimer();
            }

            _logger.Info("Install", "Install job " + jobId + " started for '" + record.Title + "' (helper PID "
                + job.HelperPid + ").");

            return new AutoInstallStartResult
            {
                JobId = jobId,
                Started = true,
                Update = job.LastUpdate
            };
        }

        private InstallHelperRequest CreateRequest(
            DownloadedItemRecord record,
            InstallOptions options,
            string jobId,
            string normalizedInstallPath,
            string statusPath,
            string helperLogPath,
            string installerLogPath,
            string cancelPath)
        {
            return new InstallHelperRequest
            {
                JobId = jobId,
                Title = record.Title,
                InstallerPath = record.InstallerPath,
                InstallerKind = record.InstallerKind,
                IsFitGirl = record.IsFitGirl,
                ModernComponents = record.ModernComponents,
                InstallPath = normalizedInstallPath,
                DownloadFolder = record.SavePath,
                AllowVisualCpp = options.AllowVisualCpp,
                AllowDirectX = options.AllowDirectX,
                AllowRuntimes = options.AllowRuntimes,
                UacAcknowledged = options.UacAcknowledged,
                LimitMemoryTo2Gb = options.LimitMemoryTo2Gb,
                StatusPath = statusPath,
                HelperLogPath = helperLogPath,
                InstallerLogPath = installerLogPath,
                EnginePath = InstallEngine.ResolveEnginePath(),
                EngineCachePath = _engineCacheDirectory,
                CancelPath = cancelPath,
                CreatedAt = DateTimeOffset.Now
            };
        }

        private bool TryLaunchHelper(
            string jobId,
            string requestPath,
            InstallHelperRequest request,
            string[] stalePaths,
            out Process helper,
            out AutoInstallStartResult failure)
        {
            helper = null;
            failure = null;

            try
            {
                Directory.CreateDirectory(_installsDirectory);
                Directory.CreateDirectory(_logsDirectory);
                try
                {
                    if (stalePaths != null)
                    {
                        foreach (var stale in stalePaths)
                        {
                            if (!string.IsNullOrWhiteSpace(stale) && File.Exists(stale))
                            {
                                File.Delete(stale);
                            }
                        }
                    }
                }
                catch (Exception)
                {
                    // A fresh job id should never collide; stale files are ignored.
                }

                InstallJobProtocol.WriteRequest(requestPath, request);
            }
            catch (Exception exception)
            {
                _logger.Error("Install", "The install request could not be written.", exception);
                failure = new AutoInstallStartResult
                {
                    JobId = jobId,
                    Started = false,
                    Error = "The install request could not be prepared: " + exception.Message
                };
                return false;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = ResolveLauncherPath(),
                Arguments = InstallHelperHost.ArgumentName + " \"" + requestPath + "\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            try
            {
                var starter = HelperProcessStarter;
                helper = starter != null ? starter(startInfo) : Process.Start(startInfo);
            }
            catch (Win32Exception exception)
            {
                if (IsUacCancelled(exception))
                {
                    _logger.Info("Install", "The user cancelled the Windows administrator prompt for " + jobId + ".");
                    failure = new AutoInstallStartResult
                    {
                        JobId = jobId,
                        Started = false,
                        UacCancelled = true,
                        Error = UacCancelledMessage
                    };
                    return false;
                }

                _logger.Error("Install", "The elevated install helper could not be started.", exception);
                failure = new AutoInstallStartResult
                {
                    JobId = jobId,
                    Started = false,
                    Error = "The installer could not be started: " + exception.Message
                };
                return false;
            }
            catch (Exception exception)
            {
                _logger.Error("Install", "The elevated install helper could not be started.", exception);
                failure = new AutoInstallStartResult
                {
                    JobId = jobId,
                    Started = false,
                    Error = "The installer could not be started: " + exception.Message
                };
                return false;
            }

            if (helper == null)
            {
                failure = new AutoInstallStartResult
                {
                    JobId = jobId,
                    Started = false,
                    Error = "The installer helper did not start."
                };
                return false;
            }

            return true;
        }

        /// <summary>
        /// Launches the elevated helper as soon as a download starts (Auto
        /// installation ON). The helper waits for the download to finish; once
        /// <see cref="AdoptJob"/> hands it the resolved install request it
        /// starts installing right away with no second UAC prompt. A cancelled
        /// prompt reports <see cref="AutoInstallStartResult.UacCancelled"/> and
        /// the normal completion flow asks again when the download finishes.
        /// </summary>
        public AutoInstallStartResult BeginWaitingJob(string title, string downloadFolder, InstallOptions options)
        {
            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            if (!options.UacAcknowledged)
            {
                return new AutoInstallStartResult
                {
                    Started = false,
                    UacCancelled = true,
                    Error = UacCancelledMessage
                };
            }

            var jobId = InstallJobProtocol.NewJobId();
            var requestPath = InstallJobProtocol.RequestPath(_installsDirectory, jobId);
            var statusPath = InstallJobProtocol.StatusPath(_installsDirectory, jobId);
            var cancelPath = InstallJobProtocol.CancelPath(_installsDirectory, jobId);
            var startRequestPath = InstallJobProtocol.StartRequestPath(_installsDirectory, jobId);
            var startMarkerPath = InstallJobProtocol.StartMarkerPath(_installsDirectory, jobId);
            var helperLogPath = Path.Combine(_logsDirectory, "install-" + jobId + ".log");
            var installerLogPath = Path.Combine(_logsDirectory, "installer-" + jobId + ".log");

            var request = new InstallHelperRequest
            {
                JobId = jobId,
                Title = title,
                WaitForStart = true,
                StartRequestPath = startRequestPath,
                StartMarkerPath = startMarkerPath,
                ParentPid = SafePid(Process.GetCurrentProcess()),
                DownloadFolder = downloadFolder,
                AllowVisualCpp = options.AllowVisualCpp,
                AllowDirectX = options.AllowDirectX,
                AllowRuntimes = options.AllowRuntimes,
                UacAcknowledged = options.UacAcknowledged,
                LimitMemoryTo2Gb = options.LimitMemoryTo2Gb,
                StatusPath = statusPath,
                HelperLogPath = helperLogPath,
                InstallerLogPath = installerLogPath,
                EnginePath = InstallEngine.ResolveEnginePath(),
                EngineCachePath = _engineCacheDirectory,
                CancelPath = cancelPath,
                CreatedAt = DateTimeOffset.Now
            };

            Process helper;
            AutoInstallStartResult failure;
            if (!TryLaunchHelper(
                jobId,
                requestPath,
                request,
                new[] { statusPath, cancelPath, startRequestPath, startMarkerPath },
                out helper,
                out failure))
            {
                return failure;
            }

            var now = DateTimeOffset.Now;
            var job = new ActiveJob
            {
                JobId = jobId,
                RequestPath = requestPath,
                StatusPath = statusPath,
                CancelPath = cancelPath,
                StartRequestPath = startRequestPath,
                StartMarkerPath = startMarkerPath,
                WaitingForStart = true,
                HelperProcess = helper,
                HelperPid = SafePid(helper),
                InstallerLogPath = installerLogPath,
                HelperLogPath = helperLogPath,
                StartedAt = now,
                LastChangeUtc = DateTime.UtcNow
            };
            job.LastUpdate = new InstallJobUpdate
            {
                JobId = jobId,
                State = InstallJobStates.Running,
                IsTerminal = false,
                Message = InstallHelperHost.WaitingForDownloadMessage,
                Phase = InstallPhases.Starting,
                Activity = InstallHelperHost.WaitingForDownloadActivity,
                InstallerLogPath = installerLogPath,
                HelperLogPath = helperLogPath,
                UpdatedAt = now
            };

            lock (_gate)
            {
                if (_disposed)
                {
                    // The waiting helper has no job record to clean up yet;
                    // the cancel marker stops it as soon as it polls.
                    try
                    {
                        Directory.CreateDirectory(_installsDirectory);
                        File.WriteAllText(cancelPath, DateTimeOffset.Now.ToString("o"));
                    }
                    catch (Exception)
                    {
                        // Best effort while shutting down.
                    }

                    return new AutoInstallStartResult
                    {
                        JobId = jobId,
                        Started = false,
                        Error = "GameDrop is shutting down."
                    };
                }

                _jobs[jobId] = job;
                // The helper's waiting status matches this initial update, so
                // no status-only update is raised for a job that has no card
                // yet.
                RememberHelperState(job, job.LastUpdate);
                EnsureTimer();
            }

            _logger.Info("Install", "Waiting helper " + jobId + " started for '" + (title ?? "download") + "' (helper PID "
                + job.HelperPid + ").");

            return new AutoInstallStartResult
            {
                JobId = jobId,
                Started = true,
                Update = job.LastUpdate
            };
        }

        /// <summary>
        /// Releases the helper that has been waiting since download start: the
        /// fully resolved install request is written to the start request path
        /// and then the start marker is written. The helper picks it up within a
        /// poll and installs immediately. Returns Started=false when the waiting
        /// helper is gone or cannot be used; the caller then falls back to
        /// <see cref="BeginJob"/>.
        /// </summary>
        public AutoInstallStartResult AdoptJob(DownloadedItemRecord record, InstallOptions options, string jobId)
        {
            if (record == null)
            {
                throw new ArgumentNullException(nameof(record));
            }

            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            if (string.IsNullOrWhiteSpace(jobId))
            {
                return AdoptFailed(jobId, "No waiting install helper was found.");
            }

            ActiveJob job;
            lock (_gate)
            {
                if (_disposed)
                {
                    return AdoptFailed(jobId, "GameDrop is shutting down.");
                }

                if (!_jobs.TryGetValue(jobId, out job)
                    || job == null
                    || !job.WaitingForStart
                    || job.AdoptStarted
                    || job.CancelRequested)
                {
                    return AdoptFailed(jobId, "No waiting install helper was found.");
                }

                job.AdoptStarted = true;
            }

            if (!IsHelperAlive(job))
            {
                return AdoptFailed(jobId, "The waiting install helper is no longer running.");
            }

            if (!options.UacAcknowledged)
            {
                return AdoptFailed(jobId, UacCancelledMessage);
            }

            if (string.IsNullOrWhiteSpace(record.InstallerPath) || !File.Exists(record.InstallerPath))
            {
                return AdoptFailed(jobId, "The installer file is no longer in the download folder.");
            }

            string normalizedPath;
            string pathError;
            if (!InstallPathHelper.TryNormalize(options.InstallPath, out normalizedPath, out pathError))
            {
                return AdoptFailed(jobId, pathError);
            }

            if (InstallPathHelper.IsSameOrInside(normalizedPath, record.SavePath))
            {
                return AdoptFailed(jobId, "Choose an install folder outside the download folder.");
            }

            var request = CreateRequest(record, options, jobId, normalizedPath, job.StatusPath, job.HelperLogPath, job.InstallerLogPath, job.CancelPath);
            request.StartRequestPath = job.StartRequestPath;
            request.StartMarkerPath = job.StartMarkerPath;
            request.WaitForStart = false;

            try
            {
                Directory.CreateDirectory(_installsDirectory);
                InstallJobProtocol.WriteRequest(job.StartRequestPath, request);
                File.WriteAllText(job.StartMarkerPath, DateTimeOffset.Now.ToString("o"));
            }
            catch (Exception exception)
            {
                _logger.Warn("Install", "The waiting helper for job " + jobId + " could not be released.", exception);
                return AdoptFailed(jobId, "The waiting installer could not be released: " + exception.Message);
            }

            var now = DateTimeOffset.Now;
            var update = new InstallJobUpdate
            {
                JobId = jobId,
                State = InstallJobStates.Running,
                IsTerminal = false,
                Message = "Starting the installer…",
                Phase = InstallPhases.Starting,
                Activity = "Waiting for the installer to initialize…",
                InstallerLogPath = job.InstallerLogPath,
                HelperLogPath = job.HelperLogPath,
                UpdatedAt = now
            };

            lock (_gate)
            {
                job.WaitingForStart = false;
                job.LastUpdate = update;
                job.LastChangeUtc = DateTime.UtcNow;
                job.AdoptedUtc = now;
                RememberHelperState(job, update);
            }

            _logger.Info("Install", "Waiting helper " + jobId + " released for '" + record.Title + "'.");
            return new AutoInstallStartResult
            {
                JobId = jobId,
                Started = true,
                Update = update
            };
        }

        private static AutoInstallStartResult AdoptFailed(string jobId, string error)
        {
            return new AutoInstallStartResult
            {
                JobId = jobId,
                Started = false,
                Error = error
            };
        }

        /// <summary>
        /// Asks a running job to stop. The elevated helper notices the marker
        /// file and kills the installer; the UI is switched to the cancelling
        /// phase immediately so the click always has visible feedback.
        /// Returns false when the job is not being tracked (already finished
        /// or never started).
        /// </summary>
        public bool CancelJob(string jobId)
        {
            if (string.IsNullOrWhiteSpace(jobId))
            {
                return false;
            }

            InstallJobUpdate update = null;
            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }

                ActiveJob job;
                if (!_jobs.TryGetValue(jobId, out job))
                {
                    return false;
                }

                if (job.LastUpdate != null && job.LastUpdate.IsTerminal)
                {
                    return false;
                }

                if (job.CancelRequested)
                {
                    return true;
                }

                job.CancelRequested = true;
                try
                {
                    Directory.CreateDirectory(_installsDirectory);
                    File.WriteAllText(job.CancelPath, DateTimeOffset.Now.ToString("o"));
                }
                catch (Exception exception)
                {
                    _logger.Warn("Install", "Could not write the cancel marker for job " + jobId + ".", exception);
                }

                var current = job.LastUpdate;
                update = new InstallJobUpdate
                {
                    JobId = job.JobId,
                    State = InstallJobStates.Running,
                    IsTerminal = false,
                    Message = CancellingMessage,
                    Phase = InstallPhases.Cancelling,
                    Activity = CancellingActivity,
                    ProgressPercent = current != null ? current.ProgressPercent : null,
                    BytesWritten = current != null ? current.BytesWritten : 0,
                    TotalBytes = current != null ? current.TotalBytes : null,
                    SpeedBytesPerSecond = null,
                    EtaSeconds = null,
                    FilesInstalled = current != null ? current.FilesInstalled : 0,
                    ElapsedSeconds = current != null ? current.ElapsedSeconds : 0,
                    HelperLogPath = job.HelperLogPath,
                    InstallerLogPath = job.InstallerLogPath,
                    Dependencies = current != null ? RuntimeDependencyStatus.CloneList(current.Dependencies) : null,
                    DependenciesHandled = current != null && current.DependenciesHandled,
                    UpdatedAt = DateTimeOffset.Now
                };
                ApplyCancelOverride(update);
                job.LastUpdate = update;
                RememberHelperState(job, update);
            }

            _logger.Info("Install", "Cancel requested for install job " + jobId + ".");
            RaiseJobUpdated(update);
            return true;
        }

        /// <summary>
        /// Reconnects to a job that was running when GameDrop last closed. It
        /// never launches a second elevated helper.
        /// </summary>
        public AutoInstallStartResult ResumeJob(DownloadedItemRecord record)
        {
            if (record == null)
            {
                throw new ArgumentNullException(nameof(record));
            }

            var jobId = record.LastJobId;
            if (string.IsNullOrWhiteSpace(jobId))
            {
                return Interrupted(jobId, "The installation was interrupted before it started.");
            }

            var statusPath = InstallJobProtocol.StatusPath(_installsDirectory, jobId);
            var cancelPath = InstallJobProtocol.CancelPath(_installsDirectory, jobId);
            var cancelRequested = false;
            try
            {
                cancelRequested = File.Exists(cancelPath);
            }
            catch (Exception)
            {
                cancelRequested = false;
            }

            var status = InstallJobProtocol.ReadStatus(statusPath);
            if (status == null)
            {
                if (cancelRequested)
                {
                    return CancelledResult(jobId);
                }

                return Interrupted(jobId, "The installation was interrupted. Press Install to try again.");
            }

            var update = ToUpdate(status, record);
            if (update.IsTerminal)
            {
                return new AutoInstallStartResult
                {
                    JobId = jobId,
                    Started = true,
                    Update = update
                };
            }

            if (!IsProcessAlive(status.HelperPid))
            {
                if (cancelRequested)
                {
                    return CancelledResult(jobId);
                }

                return Interrupted(jobId, "The installation was interrupted because its helper is no longer running. Press Install to try again.");
            }

            var helperLogPath = status.HelperLogPath ?? Path.Combine(_logsDirectory, "install-" + jobId + ".log");
            var installerLogPath = status.InstallerLogPath ?? Path.Combine(_logsDirectory, "installer-" + jobId + ".log");
            update.HelperLogPath = helperLogPath;
            update.InstallerLogPath = installerLogPath;
            if (cancelRequested)
            {
                ApplyCancelOverride(update);
            }

            var job = new ActiveJob
            {
                JobId = jobId,
                RequestPath = InstallJobProtocol.RequestPath(_installsDirectory, jobId),
                StatusPath = statusPath,
                CancelPath = cancelPath,
                CancelRequested = cancelRequested,
                HelperPid = status.HelperPid,
                InstallerLogPath = installerLogPath,
                HelperLogPath = helperLogPath,
                StartedAt = status.StartedAt == default(DateTimeOffset) ? DateTimeOffset.Now : status.StartedAt,
                LastChangeUtc = DateTime.UtcNow,
                LastUpdate = update
            };
            RememberHelperState(job, update);

            lock (_gate)
            {
                if (_disposed)
                {
                    return Interrupted(jobId, "GameDrop is shutting down.");
                }

                _jobs[jobId] = job;
                EnsureTimer();
            }

            _logger.Info("Install", "Monitoring resumed for install job " + jobId + ".");
            return new AutoInstallStartResult
            {
                JobId = jobId,
                Started = true,
                Update = update
            };
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (_timer != null)
                {
                    _timer.Dispose();
                    _timer = null;
                }

                // Stop helpers that were launched in waiting mode at download
                // start; they have no install job UI yet and must not linger
                // (the parent-exit check in the helper is a second safety net).
                foreach (var job in _jobs.Values)
                {
                    if (!job.WaitingForStart || string.IsNullOrWhiteSpace(job.CancelPath))
                    {
                        continue;
                    }

                    try
                    {
                        Directory.CreateDirectory(_installsDirectory);
                        File.WriteAllText(job.CancelPath, DateTimeOffset.Now.ToString("o"));
                    }
                    catch (Exception)
                    {
                        // Best effort while shutting down.
                    }
                }

                _jobs.Clear();
            }
        }

        private static string ResolveEngineCacheDirectory(string installsDirectory, string configured)
        {
            if (!string.IsNullOrWhiteSpace(configured))
            {
                try
                {
                    return Path.GetFullPath(configured);
                }
                catch (Exception)
                {
                    // Fall through to the derived location.
                }
            }

            try
            {
                var trimmed = installsDirectory.TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
                var root = Path.GetDirectoryName(trimmed);
                if (!string.IsNullOrEmpty(root))
                {
                    return Path.Combine(root, "engine-cache");
                }
            }
            catch (Exception)
            {
                // Fall through to the temporary cache folder.
            }

            return Path.Combine(Path.GetTempPath(), "GameDrop", "engine-cache");
        }

        private void EnsureTimer()
        {
            if (_timer == null)
            {
                _timer = new Timer(Poll, null, PollMilliseconds, PollMilliseconds);
            }
            else
            {
                // The timer is paused when the last job finishes; a new job
                // (for example a retry after cancelling) must wake it up again.
                _timer.Change(PollMilliseconds, PollMilliseconds);
            }
        }

        private void Poll(object state)
        {
            List<InstallJobUpdate> updates = null;
            try
            {
                lock (_gate)
                {
                    if (_disposed || _jobs.Count == 0)
                    {
                        return;
                    }

                    foreach (var job in _jobs.Values.ToList())
                    {
                        ActiveJob completedJob;
                        var update = PollJob(job, out completedJob);
                        if (update != null)
                        {
                            if (updates == null)
                            {
                                updates = new List<InstallJobUpdate>();
                            }

                            updates.Add(update);
                        }

                        if (completedJob != null)
                        {
                            _jobs.Remove(job.JobId);
                        }
                    }

                    if (_jobs.Count == 0 && _timer != null)
                    {
                        _timer.Change(Timeout.Infinite, Timeout.Infinite);
                    }
                }
            }
            catch (Exception exception)
            {
                _logger.Warn("Install", "Polling an install job failed.", exception);
            }

            if (updates != null)
            {
                foreach (var update in updates)
                {
                    RaiseJobUpdated(update);
                }
            }
        }

        private void RaiseJobUpdated(InstallJobUpdate update)
        {
            var handler = JobUpdated;
            if (handler == null)
            {
                return;
            }

            try
            {
                handler(this, update);
            }
            catch (Exception exception)
            {
                _logger.Warn("Install", "An install update listener failed.", exception);
            }
        }

        private InstallJobUpdate PollJob(ActiveJob job, out ActiveJob completedJob)
        {
            completedJob = null;
            var status = InstallJobProtocol.ReadStatus(job.StatusPath);
            var nowUtc = DateTime.UtcNow;
            var cancelRequested = job.CancelRequested || HasCancelMarker(job);

            if (status != null)
            {
                var update = ToUpdate(status, null);
                update.HelperLogPath = update.HelperLogPath ?? job.HelperLogPath;
                update.InstallerLogPath = update.InstallerLogPath ?? job.InstallerLogPath;

                if (update.IsTerminal)
                {
                    job.LastUpdate = update;
                    completedJob = job;
                    _logger.Info("Install", "Install job " + job.JobId + " finished: " + update.State + ".");
                    return update;
                }

                if (cancelRequested)
                {
                    ApplyCancelOverride(update);
                }

                if (!string.Equals(job.LastHelperState, update.State, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(job.LastHelperMessage, update.Message, StringComparison.Ordinal)
                    || !string.Equals(job.LastHelperPhase, update.Phase, StringComparison.Ordinal)
                    || !string.Equals(job.LastHelperActivity, update.Activity, StringComparison.Ordinal)
                    || job.LastHelperProgressPercent != update.ProgressPercent
                    || job.LastHelperBytesWritten != update.BytesWritten
                    || job.LastHelperTotalBytes != update.TotalBytes
                    || job.LastHelperSpeed != update.SpeedBytesPerSecond
                    || job.LastHelperEta != update.EtaSeconds
                    || job.LastHelperFilesInstalled != update.FilesInstalled
                    || job.LastHelperElapsedSeconds != update.ElapsedSeconds
                    || !string.Equals(job.LastHelperDependencies, DependencySignature(update), StringComparison.Ordinal))
                {
                    RememberHelperState(job, update);
                    job.LastChangeUtc = nowUtc;
                    job.LastUpdate = update;
                    return update;
                }

                if (!IsHelperAlive(job))
                {
                    if (!job.HelperExitSeenUtc.HasValue)
                    {
                        job.HelperExitSeenUtc = nowUtc;
                    }
                    else if ((nowUtc - job.HelperExitSeenUtc.Value).TotalMilliseconds >= 900)
                    {
                        // One last read in case the helper wrote its terminal
                        // state immediately before exiting.
                        var finalStatus = InstallJobProtocol.ReadStatus(job.StatusPath);
                        var finalUpdate = finalStatus == null ? null : ToUpdate(finalStatus, null);
                        if (finalUpdate != null && finalUpdate.IsTerminal)
                        {
                            finalUpdate.HelperLogPath = finalUpdate.HelperLogPath ?? job.HelperLogPath;
                            finalUpdate.InstallerLogPath = finalUpdate.InstallerLogPath ?? job.InstallerLogPath;
                            job.LastUpdate = finalUpdate;
                            completedJob = job;
                            return finalUpdate;
                        }

                        if (cancelRequested)
                        {
                            var cancelled = CreateCancelledUpdate(job);
                            job.LastUpdate = cancelled;
                            completedJob = job;
                            _logger.Info("Install", "Install job " + job.JobId + " stopped after cancel.");
                            return cancelled;
                        }

                        var failed = new InstallJobUpdate
                        {
                            JobId = job.JobId,
                            State = InstallJobStates.Failed,
                            IsTerminal = true,
                            Message = "The install helper stopped before reporting a result. Open the install log for details.",
                            HelperLogPath = job.HelperLogPath,
                            InstallerLogPath = job.InstallerLogPath,
                            UpdatedAt = DateTimeOffset.Now
                        };
                        job.LastUpdate = failed;
                        completedJob = job;
                        _logger.Warn("Install", "Install job " + job.JobId + " helper exited without a terminal status.");
                        return failed;
                    }
                }
                else
                {
                    job.HelperExitSeenUtc = null;
                }

                return null;
            }

            // No status file yet. The helper writes it immediately on startup.
            if (IsHelperAlive(job))
            {
                if ((nowUtc - job.StartedAt.UtcDateTime).TotalSeconds > 30 && !job.WarnedNoStatus)
                {
                    job.WarnedNoStatus = true;
                    _logger.Warn("Install", "Install job " + job.JobId + " helper has not written a status file yet.");
                }

                return null;
            }

            if (!job.MissingStatusExitSeenUtc.HasValue)
            {
                job.MissingStatusExitSeenUtc = nowUtc;
                return null;
            }

            if ((nowUtc - job.MissingStatusExitSeenUtc.Value).TotalMilliseconds < 900)
            {
                return null;
            }

            if (cancelRequested)
            {
                var cancelledBeforeStatus = CreateCancelledUpdate(job);
                job.LastUpdate = cancelledBeforeStatus;
                completedJob = job;
                _logger.Info("Install", "Install job " + job.JobId + " stopped after cancel before writing a status file.");
                return cancelledBeforeStatus;
            }

            var missing = new InstallJobUpdate
            {
                JobId = job.JobId,
                State = InstallJobStates.Failed,
                IsTerminal = true,
                Message = "The install helper closed before reporting a result. Press Install to try again.",
                HelperLogPath = job.HelperLogPath,
                InstallerLogPath = job.InstallerLogPath,
                UpdatedAt = DateTimeOffset.Now
            };
            job.LastUpdate = missing;
            completedJob = job;
            _logger.Warn("Install", "Install job " + job.JobId + " helper exited without writing a status file.");
            return missing;
        }

        private static void ApplyCancelOverride(InstallJobUpdate update)
        {
            update.State = InstallJobStates.Running;
            update.IsTerminal = false;
            update.Phase = InstallPhases.Cancelling;
            update.Message = CancellingMessage;
            update.Activity = CancellingActivity;
            update.EtaSeconds = null;
            update.SpeedBytesPerSecond = null;
        }

        private static bool HasCancelMarker(ActiveJob job)
        {
            try
            {
                return job != null
                    && !string.IsNullOrWhiteSpace(job.CancelPath)
                    && File.Exists(job.CancelPath);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static InstallJobUpdate CreateCancelledUpdate(ActiveJob job)
        {
            var current = job.LastUpdate;
            return new InstallJobUpdate
            {
                JobId = job.JobId,
                State = InstallJobStates.Cancelled,
                IsTerminal = true,
                Message = CancelledMessage,
                Phase = InstallPhases.Cancelling,
                Activity = "Stopped.",
                ProgressPercent = current != null ? current.ProgressPercent : null,
                BytesWritten = current != null ? current.BytesWritten : 0,
                TotalBytes = current != null ? current.TotalBytes : null,
                SpeedBytesPerSecond = null,
                EtaSeconds = null,
                FilesInstalled = current != null ? current.FilesInstalled : 0,
                ElapsedSeconds = current != null ? current.ElapsedSeconds : 0,
                HelperLogPath = job.HelperLogPath,
                InstallerLogPath = job.InstallerLogPath,
                Dependencies = current != null ? RuntimeDependencyStatus.CloneList(current.Dependencies) : null,
                DependenciesHandled = current != null && current.DependenciesHandled,
                UpdatedAt = DateTimeOffset.Now
            };
        }

        private static void RememberHelperState(ActiveJob job, InstallJobUpdate update)
        {
            job.LastHelperState = update.State;
            job.LastHelperMessage = update.Message;
            job.LastHelperPhase = update.Phase;
            job.LastHelperActivity = update.Activity;
            job.LastHelperProgressPercent = update.ProgressPercent;
            job.LastHelperBytesWritten = update.BytesWritten;
            job.LastHelperTotalBytes = update.TotalBytes;
            job.LastHelperSpeed = update.SpeedBytesPerSecond;
            job.LastHelperEta = update.EtaSeconds;
            job.LastHelperFilesInstalled = update.FilesInstalled;
            job.LastHelperElapsedSeconds = update.ElapsedSeconds;
            job.LastHelperDependencies = DependencySignature(update);
        }

        private static string DependencySignature(InstallJobUpdate update)
        {
            if (update == null)
            {
                return string.Empty;
            }

            if (update.Dependencies == null || update.Dependencies.Count == 0)
            {
                return update.DependenciesHandled ? "handled" : string.Empty;
            }

            var builder = new StringBuilder();
            foreach (var item in update.Dependencies)
            {
                if (item == null)
                {
                    continue;
                }

                builder.Append(item.Id).Append('|')
                    .Append(item.State).Append('|');
                if (item.ProgressPercent.HasValue)
                {
                    builder.Append(((int)Math.Round(item.ProgressPercent.Value)).ToString(CultureInfo.InvariantCulture));
                }

                builder.Append(';');
            }

            builder.Append(update.DependenciesHandled ? "handled" : "open");
            return builder.ToString();
        }

        private static InstallJobUpdate ToUpdate(InstallHelperStatus status, DownloadedItemRecord record)
        {
            var state = string.IsNullOrWhiteSpace(status.State)
                ? InstallJobStates.Running
                : status.State.Trim().ToLowerInvariant();
            var terminal = state == InstallJobStates.Succeeded
                || state == InstallJobStates.Failed
                || state == InstallJobStates.Cancelled;
            var message = string.IsNullOrWhiteSpace(status.Message)
                ? DefaultMessage(state)
                : status.Message;

            double? progress = null;
            if (status.ProgressPercent.HasValue
                && !double.IsNaN(status.ProgressPercent.Value)
                && !double.IsInfinity(status.ProgressPercent.Value))
            {
                progress = Math.Max(0d, Math.Min(100d, status.ProgressPercent.Value));
            }

            long? totalBytes = status.TotalBytes.HasValue && status.TotalBytes.Value > 0
                ? status.TotalBytes
                : null;

            double? speed = null;
            if (status.SpeedBytesPerSecond.HasValue
                && !double.IsNaN(status.SpeedBytesPerSecond.Value)
                && !double.IsInfinity(status.SpeedBytesPerSecond.Value)
                && status.SpeedBytesPerSecond.Value > 0d)
            {
                speed = status.SpeedBytesPerSecond.Value;
            }

            int? eta = status.EtaSeconds.HasValue && status.EtaSeconds.Value >= 0
                ? status.EtaSeconds
                : null;

            return new InstallJobUpdate
            {
                JobId = string.IsNullOrWhiteSpace(status.JobId)
                    ? (record == null ? null : record.LastJobId)
                    : status.JobId,
                State = state,
                IsTerminal = terminal,
                Message = message,
                Phase = string.IsNullOrWhiteSpace(status.Phase) ? null : status.Phase.Trim().ToLowerInvariant(),
                Activity = string.IsNullOrWhiteSpace(status.Activity) ? null : status.Activity.Trim(),
                ProgressPercent = progress,
                BytesWritten = status.BytesWritten < 0 ? 0 : status.BytesWritten,
                TotalBytes = totalBytes,
                SpeedBytesPerSecond = speed,
                EtaSeconds = eta,
                FilesInstalled = status.FilesInstalled < 0 ? 0 : status.FilesInstalled,
                ElapsedSeconds = status.ElapsedSeconds < 0 ? 0 : status.ElapsedSeconds,
                ExitCode = status.ExitCode,
                HelperLogPath = status.HelperLogPath,
                InstallerLogPath = status.InstallerLogPath,
                Dependencies = RuntimeDependencyStatus.CloneList(status.Dependencies),
                DependenciesHandled = status.DependenciesHandled,
                UpdatedAt = status.UpdatedAt == default(DateTimeOffset) ? DateTimeOffset.Now : status.UpdatedAt
            };
        }

        private static string DefaultMessage(string state)
        {
            switch (state)
            {
                case InstallJobStates.Succeeded:
                    return "Installation finished successfully.";
                case InstallJobStates.Cancelled:
                    return CancelledMessage;
                case InstallJobStates.Failed:
                    return "The installer did not finish.";
                default:
                    return "Starting the installer…";
            }
        }

        private static AutoInstallStartResult Interrupted(string jobId, string message)
        {
            return new AutoInstallStartResult
            {
                JobId = jobId,
                Started = false,
                Error = message,
                Update = new InstallJobUpdate
                {
                    JobId = jobId,
                    State = InstallJobStates.Failed,
                    IsTerminal = true,
                    Message = message,
                    UpdatedAt = DateTimeOffset.Now
                }
            };
        }

        private static AutoInstallStartResult CancelledResult(string jobId)
        {
            return new AutoInstallStartResult
            {
                JobId = jobId,
                Started = true,
                Update = new InstallJobUpdate
                {
                    JobId = jobId,
                    State = InstallJobStates.Cancelled,
                    IsTerminal = true,
                    Message = CancelledMessage,
                    Phase = InstallPhases.Cancelling,
                    Activity = "Stopped.",
                    UpdatedAt = DateTimeOffset.Now
                }
            };
        }

        private static bool IsHelperAlive(ActiveJob job)
        {
            if (job.HelperProcess != null)
            {
                try
                {
                    if (!job.HelperProcess.HasExited)
                    {
                        return true;
                    }

                    return false;
                }
                catch (Exception)
                {
                    return IsProcessAlive(job.HelperPid);
                }
            }

            return IsProcessAlive(job.HelperPid);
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

        private static int SafePid(Process process)
        {
            try
            {
                return process == null ? 0 : process.Id;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static bool IsUacCancelled(Win32Exception exception)
        {
            if (exception == null)
            {
                return false;
            }

            if (exception.NativeErrorCode == ErrorCancelled)
            {
                return true;
            }

            return exception.HResult == unchecked((int)0x800704C7);
        }

        private static string ResolveLauncherPath()
        {
            try
            {
                var main = Process.GetCurrentProcess().MainModule;
                if (main != null && !string.IsNullOrWhiteSpace(main.FileName))
                {
                    return main.FileName;
                }
            }
            catch (Exception)
            {
                // Fall back to the entry assembly below.
            }

            var assembly = Assembly.GetEntryAssembly();
            if (assembly != null && !string.IsNullOrWhiteSpace(assembly.Location))
            {
                return assembly.Location;
            }

            return "GameDrop.exe";
        }

        private sealed class ActiveJob
        {
            public string JobId;
            public string RequestPath;
            public string StatusPath;
            public string CancelPath;
            public string StartRequestPath;
            public string StartMarkerPath;
            public bool WaitingForStart;
            public bool AdoptStarted;
            public DateTimeOffset? AdoptedUtc;
            public Process HelperProcess;
            public int HelperPid;
            public string InstallerLogPath;
            public string HelperLogPath;
            public DateTimeOffset StartedAt;
            public DateTime LastChangeUtc;
            public DateTime? HelperExitSeenUtc;
            public DateTime? MissingStatusExitSeenUtc;
            public bool WarnedNoStatus;
            public bool CancelRequested;
            public string LastHelperState;
            public string LastHelperMessage;
            public string LastHelperPhase;
            public string LastHelperActivity;
            public string LastHelperDependencies;
            public double? LastHelperProgressPercent;
            public long LastHelperBytesWritten;
            public long? LastHelperTotalBytes;
            public double? LastHelperSpeed;
            public int? LastHelperEta;
            public int LastHelperFilesInstalled;
            public int LastHelperElapsedSeconds;
            public InstallJobUpdate LastUpdate;
        }
    }
}
