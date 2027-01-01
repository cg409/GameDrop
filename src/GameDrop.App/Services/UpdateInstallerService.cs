using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GameDrop.App.Infrastructure;

namespace GameDrop.App.Services
{
    public enum UpdateDownloadPhase
    {
        Downloading = 0,
        Verifying = 1,
        Unpacking = 2
    }

    public sealed class UpdateDownloadProgress
    {
        public UpdateDownloadPhase Phase { get; set; }
        public long BytesReceived { get; set; }
        public long TotalBytes { get; set; }
    }

    public sealed class UpdateStagedPackage
    {
        public string Version { get; set; }
        public string WorkDirectory { get; set; }
        public string PackagePath { get; set; }
        public string PayloadDirectory { get; set; }
        public string HelperExecutablePath { get; set; }
        public string PlanPath { get; set; }
        public string BackupDirectory { get; set; }
        public long SizeBytes { get; set; }
        public string Sha256 { get; set; }
    }

    public sealed class UpdateStageResult
    {
        public bool Succeeded { get; set; }
        public string ErrorMessage { get; set; }
        public UpdateStagedPackage Stage { get; set; }
    }

    public sealed class UpdateLaunchResult
    {
        public bool Succeeded { get; set; }
        public string ErrorMessage { get; set; }
        public int HelperProcessId { get; set; }
    }

    public interface IUpdateInstaller
    {
        Task<UpdateStageResult> DownloadAndStageAsync(
            UpdateCheckResult update,
            Action<UpdateDownloadProgress> progress,
            CancellationToken cancellationToken);

        UpdateLaunchResult LaunchApplyHelper(UpdateStagedPackage stage, int parentProcessId);

        /// <summary>
        /// Returns null when the install folder can be updated in place, or a
        /// short user-facing reason when it cannot (for example when GameDrop
        /// is installed under Program Files without write access).
        /// </summary>
        string ValidateInstallLocation();

        /// <summary>
        /// Reads and removes the note left by the update helper for this
        /// launch, or returns null when there is no note.
        /// </summary>
        UpdateApplyResult ConsumeLastResult();

        void DiscardStage(UpdateStagedPackage stage);
    }

    /// <summary>
    /// In-app updater for the portable GameDrop build. Downloads the release
    /// ZIP straight from the URL GitHub advertises over HTTPS, verifies its
    /// size and the SHA-256 digest GitHub publishes for the asset, unpacks it
    /// into a private staging folder and starts a helper copy of GameDrop.exe
    /// that waits for the app to exit, swaps the files in with rollback and
    /// relaunches GameDrop.
    /// </summary>
    public sealed class UpdateInstallerService : IUpdateInstaller
    {
        private const int CopyBufferSize = 81920;
        private const long MaximumPayloadBytes = 2L * 1024L * 1024L * 1024L;
        private const int MaximumPayloadEntries = 4096;
        private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(15);

        private readonly IAppLogger _logger;
        private readonly string _updatesDirectory;
        private readonly string _installDirectory;
        private readonly string _logsDirectory;
        private readonly HttpClient _httpClient;
        private readonly Func<ProcessStartInfo, Process> _helperStarter;

        public UpdateInstallerService(
            IAppLogger logger,
            string updatesDirectory,
            string installDirectory = null,
            string logsDirectory = null,
            HttpClient httpClient = null,
            Func<ProcessStartInfo, Process> helperStarter = null)
        {
            if (string.IsNullOrWhiteSpace(updatesDirectory))
            {
                throw new ArgumentException("An updates folder is required.", nameof(updatesDirectory));
            }

            _logger = logger ?? NullAppLogger.Instance;
            _updatesDirectory = Path.GetFullPath(updatesDirectory);
            _installDirectory = NormalizeDirectory(installDirectory ?? ResolveInstallDirectory());
            var root = Path.GetDirectoryName(_updatesDirectory);
            _logsDirectory = Path.GetFullPath(
                string.IsNullOrWhiteSpace(logsDirectory)
                    ? Path.Combine(string.IsNullOrWhiteSpace(root) ? _updatesDirectory : root, "logs")
                    : logsDirectory);
            _helperStarter = helperStarter ?? (info => Process.Start(info));
            if (httpClient != null)
            {
                _httpClient = httpClient;
            }
            else
            {
                _httpClient = new HttpClient { Timeout = DownloadTimeout };
            }
        }

        public string UpdatesDirectory
        {
            get { return _updatesDirectory; }
        }

        public string InstallDirectory
        {
            get { return _installDirectory; }
        }

        public string LastResultPath
        {
            get { return Path.Combine(_updatesDirectory, UpdateApplyHost.ResultFileName); }
        }

        public static string ResolveInstallDirectory()
        {
            try
            {
                var main = Process.GetCurrentProcess().MainModule;
                if (main != null && !string.IsNullOrWhiteSpace(main.FileName))
                {
                    var directory = Path.GetDirectoryName(Path.GetFullPath(main.FileName));
                    if (!string.IsNullOrWhiteSpace(directory))
                    {
                        return directory;
                    }
                }
            }
            catch (Exception)
            {
                // Fall back to the base directory below.
            }

            var baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            return string.IsNullOrWhiteSpace(baseDirectory)
                ? Environment.CurrentDirectory
                : baseDirectory;
        }

        public async Task<UpdateStageResult> DownloadAndStageAsync(
            UpdateCheckResult update,
            Action<UpdateDownloadProgress> progress,
            CancellationToken cancellationToken)
        {
            string workDirectory = null;
            try
            {
                if (update == null || !update.CanInstallUpdate)
                {
                    return Failed("This release does not include a portable ZIP that GameDrop can install automatically.");
                }

                Uri downloadUri;
                if (string.IsNullOrWhiteSpace(update.DownloadUrl)
                    || !Uri.TryCreate(update.DownloadUrl.Trim(), UriKind.Absolute, out downloadUri)
                    || downloadUri.Scheme != Uri.UriSchemeHttps)
                {
                    return Failed("The update download link is not a secure HTTPS link.");
                }

                if (string.IsNullOrWhiteSpace(update.DownloadName)
                    || !update.DownloadName.Trim().EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    return Failed("This release does not include a portable ZIP that GameDrop can install automatically.");
                }

                if (update.DownloadSize <= 0)
                {
                    return Failed("This release does not include the update file size, so GameDrop can't verify the download.");
                }

                if (!IsSha256Hex(update.DownloadSha256))
                {
                    return Failed("This release does not include a SHA-256 checksum for the update package, so GameDrop can't verify the download.");
                }

                Directory.CreateDirectory(_updatesDirectory);
                CleanupStaleWork();

                workDirectory = Path.Combine(
                    _updatesDirectory,
                    "update-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
                        + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                Directory.CreateDirectory(workDirectory);

                var packagePath = Path.Combine(workDirectory, "package.zip");
                var partPath = packagePath + ".part";
                var payloadDirectory = Path.Combine(workDirectory, "payload");
                var helperDirectory = Path.Combine(workDirectory, "helper");

                using (var request = new HttpRequestMessage(HttpMethod.Get, downloadUri))
                {
                    request.Headers.TryAddWithoutValidation("User-Agent", "GameDrop/" + (update.CurrentVersion ?? "0.0.0"));
                    request.Headers.TryAddWithoutValidation("Accept", "application/octet-stream");

                    using (var response = await _httpClient
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                        .ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            return FailedAndCleanup(
                                workDirectory,
                                "GitHub returned HTTP " + (int)response.StatusCode + " while downloading the update.");
                        }

                        var finalUri = response.RequestMessage != null ? response.RequestMessage.RequestUri : null;
                        if (finalUri == null || finalUri.Scheme != Uri.UriSchemeHttps)
                        {
                            return FailedAndCleanup(
                                workDirectory,
                                "The update download was redirected to an insecure address.");
                        }

                        var expectedSize = update.DownloadSize > 0 ? update.DownloadSize : 0;
                        var contentLength = response.Content.Headers.ContentLength;
                        if (expectedSize > 0 && contentLength.HasValue && contentLength.Value != expectedSize)
                        {
                            return FailedAndCleanup(
                                workDirectory,
                                "The update download was not the size GitHub reported.");
                        }

                        var totalBytes = expectedSize > 0
                            ? expectedSize
                            : (contentLength.HasValue && contentLength.Value > 0 ? contentLength.Value : 0);

                        Report(progress, UpdateDownloadPhase.Downloading, 0, totalBytes);

                        long received = 0;
                        string computedHash;
                        string sizeFailure = null;
                        using (var sha = SHA256.Create())
                        {
                            using (var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            using (var destination = new FileStream(
                                partPath,
                                FileMode.Create,
                                FileAccess.Write,
                                FileShare.None,
                                CopyBufferSize,
                                true))
                            {
                                var buffer = new byte[CopyBufferSize];
                                var lastReportTicks = 0;
                                var lastPercent = -1;
                                while (true)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    var read = await source
                                        .ReadAsync(buffer, 0, buffer.Length, cancellationToken)
                                        .ConfigureAwait(false);
                                    if (read <= 0)
                                    {
                                        break;
                                    }

                                    await destination
                                        .WriteAsync(buffer, 0, read, cancellationToken)
                                        .ConfigureAwait(false);
                                    sha.TransformBlock(buffer, 0, read, null, 0);
                                    received += read;

                                    if (totalBytes > 0 && received > totalBytes)
                                    {
                                        sizeFailure = "The update download was larger than the size GitHub reported.";
                                        break;
                                    }

                                    var percent = totalBytes > 0
                                        ? (int)Math.Min(100, received * 100 / totalBytes)
                                        : -1;
                                    var now = Environment.TickCount;
                                    if (percent != lastPercent
                                        || progress == null
                                        || unchecked(now - lastReportTicks) >= 150)
                                    {
                                        lastPercent = percent;
                                        lastReportTicks = now;
                                        Report(progress, UpdateDownloadPhase.Downloading, received, totalBytes);
                                    }
                                }

                                if (sizeFailure == null)
                                {
                                    await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                                }
                            }

                            // The partial file must be closed before the staging
                            // folder can be deleted on Windows.
                            if (sizeFailure != null)
                            {
                                return FailedAndCleanup(workDirectory, sizeFailure);
                            }

                            sha.TransformFinalBlock(new byte[0], 0, 0);
                            computedHash = ToHex(sha.Hash);
                        }

                        if (expectedSize > 0 && received != expectedSize)
                        {
                            return FailedAndCleanup(
                                workDirectory,
                                "The update download was incomplete (" + received.ToString(CultureInfo.InvariantCulture)
                                    + " of " + expectedSize.ToString(CultureInfo.InvariantCulture) + " bytes).");
                        }

                        Report(progress, UpdateDownloadPhase.Verifying, totalBytes, totalBytes);

                        if (!string.Equals(computedHash, update.DownloadSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            return FailedAndCleanup(
                                workDirectory,
                                "The downloaded update did not match the published SHA-256 checksum.");
                        }

                        File.Move(partPath, packagePath);

                        Report(progress, UpdateDownloadPhase.Unpacking, totalBytes, totalBytes);

                        Directory.CreateDirectory(payloadDirectory);
                        var extractError = ExtractPackage(packagePath, payloadDirectory);
                        if (extractError != null)
                        {
                            return FailedAndCleanup(workDirectory, extractError);
                        }

                        if (!File.Exists(Path.Combine(payloadDirectory, "GameDrop.exe")))
                        {
                            return FailedAndCleanup(workDirectory, "The update package does not contain GameDrop.exe.");
                        }

                        Directory.CreateDirectory(helperDirectory);
                        var sourceExe = Path.Combine(_installDirectory, "GameDrop.exe");
                        if (!File.Exists(sourceExe))
                        {
                            return FailedAndCleanup(
                                workDirectory,
                                "The running GameDrop.exe could not be found to start the update helper.");
                        }

                        var helperExe = Path.Combine(helperDirectory, "GameDrop.exe");
                        File.Copy(sourceExe, helperExe, true);
                        var sourceConfig = sourceExe + ".config";
                        if (File.Exists(sourceConfig))
                        {
                            File.Copy(sourceConfig, helperExe + ".config", true);
                        }

                        var stage = new UpdateStagedPackage
                        {
                            Version = update.LatestVersion,
                            WorkDirectory = workDirectory,
                            PackagePath = packagePath,
                            PayloadDirectory = payloadDirectory,
                            HelperExecutablePath = helperExe,
                            PlanPath = Path.Combine(workDirectory, "apply.plan"),
                            BackupDirectory = Path.Combine(workDirectory, "backup"),
                            SizeBytes = received,
                            Sha256 = computedHash
                        };

                        _logger.Info(
                            "Updates",
                            "Downloaded the GameDrop " + update.LatestVersion + " package ("
                                + received.ToString(CultureInfo.InvariantCulture) + " bytes, SHA-256 " + computedHash + ").");
                        return new UpdateStageResult { Succeeded = true, Stage = stage };
                    }
                }
            }
            catch (OperationCanceledException)
            {
                Cleanup(workDirectory);
                return Failed(
                    cancellationToken.IsCancellationRequested
                        ? "The update download was cancelled."
                        : "The update download timed out. Try again.");
            }
            catch (Exception exception)
            {
                _logger.Warn("Updates", "The update package could not be downloaded.", exception);
                Cleanup(workDirectory);
                return Failed("The update could not be downloaded: " + exception.Message);
            }
        }

        public UpdateLaunchResult LaunchApplyHelper(UpdateStagedPackage stage, int parentProcessId)
        {
            if (stage == null
                || string.IsNullOrWhiteSpace(stage.WorkDirectory)
                || string.IsNullOrWhiteSpace(stage.HelperExecutablePath)
                || string.IsNullOrWhiteSpace(stage.PlanPath)
                || string.IsNullOrWhiteSpace(stage.PayloadDirectory))
            {
                return new UpdateLaunchResult
                {
                    Succeeded = false,
                    ErrorMessage = "The staged update is incomplete. Press Update now again."
                };
            }

            try
            {
                if (!File.Exists(stage.HelperExecutablePath))
                {
                    return new UpdateLaunchResult
                    {
                        Succeeded = false,
                        ErrorMessage = "The update helper could not be found. Press Update now again."
                    };
                }

                if (!File.Exists(Path.Combine(stage.PayloadDirectory, "GameDrop.exe")))
                {
                    return new UpdateLaunchResult
                    {
                        Succeeded = false,
                        ErrorMessage = "The downloaded update is incomplete. Press Update now again."
                    };
                }

                var plan = new UpdateApplyPlan
                {
                    Version = stage.Version,
                    InstallDirectory = _installDirectory,
                    PayloadDirectory = stage.PayloadDirectory,
                    BackupDirectory = string.IsNullOrWhiteSpace(stage.BackupDirectory)
                        ? Path.Combine(stage.WorkDirectory, "backup")
                        : stage.BackupDirectory,
                    LogPath = Path.Combine(_logsDirectory, "update-" + SafeFilePart(stage.Version) + ".log"),
                    ResultPath = LastResultPath,
                    ParentProcessId = parentProcessId,
                    ParentWaitSeconds = 120,
                    Relaunch = true,
                    LaunchExe = Path.Combine(_installDirectory, "GameDrop.exe"),
                    LaunchArguments = string.Empty
                };
                plan.Write(stage.PlanPath);

                var startInfo = new ProcessStartInfo
                {
                    FileName = stage.HelperExecutablePath,
                    Arguments = UpdateApplyHost.ArgumentName + " \"" + stage.PlanPath + "\"",
                    WorkingDirectory = Path.GetDirectoryName(stage.HelperExecutablePath) ?? stage.WorkDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                var process = _helperStarter(startInfo);
                if (process == null)
                {
                    return new UpdateLaunchResult
                    {
                        Succeeded = false,
                        ErrorMessage = "The update helper did not start. Press Update now again."
                    };
                }

                var processId = 0;
                using (process)
                {
                    try
                    {
                        processId = process.Id;
                    }
                    catch (Exception)
                    {
                        // The helper started even if its process id is unavailable.
                    }
                }

                _logger.Info(
                    "Updates",
                    "Update helper started (PID " + processId.ToString(CultureInfo.InvariantCulture)
                        + ") for GameDrop " + stage.Version + ".");
                return new UpdateLaunchResult { Succeeded = true, HelperProcessId = processId };
            }
            catch (Exception exception)
            {
                _logger.Warn("Updates", "The update helper could not be started.", exception);
                return new UpdateLaunchResult
                {
                    Succeeded = false,
                    ErrorMessage = "The update helper could not be started: " + exception.Message
                };
            }
        }

        public string ValidateInstallLocation()
        {
            if (string.IsNullOrWhiteSpace(_installDirectory) || !Directory.Exists(_installDirectory))
            {
                return "GameDrop can't update itself because its app folder could not be found ("
                    + _installDirectory + "). Download the latest ZIP from the release page instead.";
            }

            var probe = Path.Combine(
                _installDirectory,
                ".gamedrop-update-check-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    // Creating the probe file is enough to prove the folder is writable.
                }

                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return "GameDrop can't update itself because its app folder isn't writable ("
                    + _installDirectory + "). Open the release page to download the latest ZIP instead.";
            }
            catch (IOException exception)
            {
                return "GameDrop can't update itself because its app folder isn't writable ("
                    + _installDirectory + "): " + exception.Message
                    + " Open the release page to download the latest ZIP instead.";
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

        public void DiscardStage(UpdateStagedPackage stage)
        {
            if (stage == null)
            {
                return;
            }

            Cleanup(stage.WorkDirectory);
        }

        /// <summary>
        /// Deletes leftover staging folders from earlier update attempts. Any
        /// folder still held by a finishing helper is skipped and removed on a
        /// later launch.
        /// </summary>
        public void CleanupStaleWork()
        {
            try
            {
                if (!Directory.Exists(_updatesDirectory))
                {
                    return;
                }

                foreach (var directory in Directory.GetDirectories(_updatesDirectory))
                {
                    Cleanup(directory);
                }
            }
            catch (Exception exception)
            {
                _logger.Debug("Updates", "Leftover update folders could not be cleaned: " + exception.Message);
            }
        }

        /// <summary>
        /// Reads and removes the note the update helper leaves for the
        /// restarted app. Returns null when there is no note.
        /// </summary>
        public UpdateApplyResult ConsumeLastResult()
        {
            try
            {
                if (!File.Exists(LastResultPath))
                {
                    return null;
                }

                var result = UpdateApplyResult.ReadFile(LastResultPath);
                try
                {
                    File.Delete(LastResultPath);
                }
                catch (Exception)
                {
                    // Leaving the note for the next launch is harmless.
                }

                return result;
            }
            catch (Exception exception)
            {
                _logger.Warn("Updates", "The last update result could not be read.", exception);
                return null;
            }
        }

        private UpdateStageResult Failed(string message)
        {
            return new UpdateStageResult { Succeeded = false, ErrorMessage = message };
        }

        private UpdateStageResult FailedAndCleanup(string workDirectory, string message)
        {
            Cleanup(workDirectory);
            return Failed(message);
        }

        private void Cleanup(string workDirectory)
        {
            if (string.IsNullOrWhiteSpace(workDirectory))
            {
                return;
            }

            try
            {
                if (Directory.Exists(workDirectory))
                {
                    ClearReadOnlyTree(workDirectory);
                    Directory.Delete(workDirectory, true);
                }
            }
            catch (Exception exception)
            {
                _logger.Debug("Updates", "The update staging folder could not be removed: " + exception.Message);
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

        private static void Report(
            Action<UpdateDownloadProgress> progress,
            UpdateDownloadPhase phase,
            long bytesReceived,
            long totalBytes)
        {
            if (progress == null)
            {
                return;
            }

            progress(new UpdateDownloadProgress
            {
                Phase = phase,
                BytesReceived = bytesReceived,
                TotalBytes = totalBytes
            });
        }

        /// <summary>
        /// Validates and extracts a portable GameDrop archive. The archive must
        /// have one top-level folder containing GameDrop.exe; paths escaping
        /// the destination are rejected before anything is written.
        /// </summary>
        private static string ExtractPackage(string packagePath, string payloadDirectory)
        {
            var payloadRoot = Path.GetFullPath(payloadDirectory);
            var rootPrefix = payloadRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? payloadRoot
                : payloadRoot + Path.DirectorySeparatorChar;

            try
            {
                using (var archive = ZipFile.OpenRead(packagePath))
                {
                    if (archive.Entries.Count == 0)
                    {
                        return "The update package is empty.";
                    }

                    string topFolder = null;
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var fileEntries = new List<ZipArchiveEntry>();
                    var relativePaths = new List<string>();
                    long totalBytes = 0;

                    foreach (var entry in archive.Entries)
                    {
                        var raw = (entry.FullName ?? string.Empty).Replace('\\', '/');
                        if (raw.Length == 0)
                        {
                            continue;
                        }

                        if (raw.EndsWith("/", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (fileEntries.Count >= MaximumPayloadEntries)
                        {
                            return "The update package contains too many files.";
                        }

                        if (raw.StartsWith("/", StringComparison.Ordinal)
                            || raw.IndexOf(':') >= 0
                            || raw.IndexOf('\0') >= 0)
                        {
                            return "The update package contains an unsafe path.";
                        }

                        var parts = raw.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length < 2)
                        {
                            return "The update package is not in the expected portable ZIP layout.";
                        }

                        for (var index = 0; index < parts.Length; index++)
                        {
                            if (parts[index] == "." || parts[index] == "..")
                            {
                                return "The update package contains an unsafe path.";
                            }
                        }

                        if (topFolder == null)
                        {
                            topFolder = parts[0];
                        }
                        else if (!string.Equals(topFolder, parts[0], StringComparison.OrdinalIgnoreCase))
                        {
                            return "The update package must have a single top-level GameDrop folder.";
                        }

                        var relative = string.Join("\\", parts, 1, parts.Length - 1);
                        if (!seen.Add(relative))
                        {
                            return "The update package contains duplicate files.";
                        }

                        totalBytes += Math.Max(0, entry.Length);
                        if (totalBytes > MaximumPayloadBytes)
                        {
                            return "The update package is unexpectedly large.";
                        }

                        fileEntries.Add(entry);
                        relativePaths.Add(relative);
                    }

                    if (fileEntries.Count == 0)
                    {
                        return "The update package is empty.";
                    }

                    long writtenBytes = 0;
                    var copyBuffer = new byte[CopyBufferSize];
                    for (var index = 0; index < fileEntries.Count; index++)
                    {
                        var destination = Path.GetFullPath(Path.Combine(payloadRoot, relativePaths[index]));
                        if (!destination.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            return "The update package contains an unsafe path.";
                        }

                        var directory = Path.GetDirectoryName(destination);
                        if (!string.IsNullOrEmpty(directory))
                        {
                            Directory.CreateDirectory(directory);
                        }

                        using (var input = fileEntries[index].Open())
                        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            while (true)
                            {
                                var read = input.Read(copyBuffer, 0, copyBuffer.Length);
                                if (read <= 0)
                                {
                                    break;
                                }

                                writtenBytes += read;
                                if (writtenBytes > MaximumPayloadBytes)
                                {
                                    return "The update package is unexpectedly large.";
                                }

                                output.Write(copyBuffer, 0, read);
                            }
                        }
                    }
                }
            }
            catch (InvalidDataException)
            {
                return "The downloaded update is not a valid ZIP package.";
            }
            catch (Exception exception)
            {
                return "The update package could not be unpacked: " + exception.Message;
            }

            return null;
        }

        private static bool IsSha256Hex(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Trim().Length != 64)
            {
                return false;
            }

            var text = value.Trim();
            for (var index = 0; index < text.Length; index++)
            {
                var character = text[index];
                var isHex = (character >= '0' && character <= '9')
                    || (character >= 'a' && character <= 'f')
                    || (character >= 'A' && character <= 'F');
                if (!isHex)
                {
                    return false;
                }
            }

            return true;
        }

        private static string ToHex(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 2);
            for (var index = 0; index < bytes.Length; index++)
            {
                builder.Append(bytes[index].ToString("x2", CultureInfo.InvariantCulture));
            }

            return builder.ToString();
        }

        private static string NormalizeDirectory(string path)
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            {
                return full;
            }

            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static string SafeFilePart(string value)
        {
            var text = string.IsNullOrWhiteSpace(value) ? "update" : value.Trim();
            var invalid = Path.GetInvalidFileNameChars();
            var builder = new StringBuilder(text.Length);
            foreach (var character in text)
            {
                var safe = true;
                for (var index = 0; index < invalid.Length; index++)
                {
                    if (invalid[index] == character)
                    {
                        safe = false;
                        break;
                    }
                }

                builder.Append(safe ? character : '_');
            }

            return builder.Length == 0 ? "update" : builder.ToString();
        }
    }
}
