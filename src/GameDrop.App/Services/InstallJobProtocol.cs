using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace GameDrop.App.Services
{
    public static class InstallJobStates
    {
        public const string Queued = "queued";
        public const string Running = "running";
        public const string Succeeded = "succeeded";
        public const string Failed = "failed";
        public const string Cancelled = "cancelled";
    }

    /// <summary>
    /// Coarse install phases reported by the helper while the installer runs.
    /// </summary>
    public static class InstallPhases
    {
        public const string Starting = "starting";
        public const string Installing = "installing";
        public const string Extracting = "extracting";
        public const string Checking = "checking";
        public const string Runtimes = "runtimes";
        public const string Dependencies = "dependencies";
        public const string Finalizing = "finalizing";
        public const string Cancelling = "cancelling";
    }

    /// <summary>
    /// Written by GameDrop before the elevated helper starts. It contains
    /// everything the helper needs, including file paths for its status and
    /// logs, so the helper does not need to touch the user's app state.
    /// </summary>
    public sealed class InstallHelperRequest
    {
        public string JobId { get; set; }
        public string Title { get; set; }
        public string InstallerPath { get; set; }
        public string InstallerKind { get; set; }
        public bool IsFitGirl { get; set; }
        public bool ModernComponents { get; set; }
        public string InstallPath { get; set; }
        public string DownloadFolder { get; set; }
        public bool AllowVisualCpp { get; set; }
        public bool AllowDirectX { get; set; }
        public bool AllowRuntimes { get; set; }
        public bool DependenciesHandled { get; set; }
        public bool UacAcknowledged { get; set; }
        public bool LimitMemoryTo2Gb { get; set; }
        public bool WaitForStart { get; set; }
        public string StartRequestPath { get; set; }
        public string StartMarkerPath { get; set; }
        public int ParentPid { get; set; }
        public string StatusPath { get; set; }
        public string HelperLogPath { get; set; }
        public string InstallerLogPath { get; set; }
        public string EnginePath { get; set; }
        public string EngineCachePath { get; set; }
        public string CancelPath { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
    }

    public sealed class InstallHelperStatus
    {
        public string JobId { get; set; }
        public string State { get; set; }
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
        public int HelperPid { get; set; }
        public int? InstallerPid { get; set; }
        public int? ExitCode { get; set; }
        public string InstallerLogPath { get; set; }
        public string HelperLogPath { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
        public List<RuntimeDependencyStatus> Dependencies { get; set; }
        public bool DependenciesHandled { get; set; }
    }

    /// <summary>
    /// JSON files shared by the desktop app and its elevated install helper.
    /// </summary>
    public static class InstallJobProtocol
    {
        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Ignore
        };

        public static string NewJobId()
        {
            return DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        }

        public static string RequestPath(string installsDirectory, string jobId)
        {
            return Path.Combine(installsDirectory, jobId + ".request.json");
        }

        public static string StatusPath(string installsDirectory, string jobId)
        {
            return Path.Combine(installsDirectory, jobId + ".status.json");
        }

        /// <summary>
        /// Marker file written by the desktop app to ask the elevated helper to
        /// stop the running installer and its child processes.
        /// </summary>
        public static string CancelPath(string installsDirectory, string jobId)
        {
            return Path.Combine(installsDirectory, jobId + ".cancel");
        }

        /// <summary>
        /// Full install request written when a download finishes and the
        /// pre-authorized helper that has been waiting since download start
        /// should begin installing. The marker file is written after this
        /// request so the helper never reads a half-written release.
        /// </summary>
        public static string StartRequestPath(string installsDirectory, string jobId)
        {
            return Path.Combine(installsDirectory, jobId + ".start-request.json");
        }

        /// <summary>
        /// Marker file written by the desktop app to release a helper that was
        /// launched in waiting mode at download start.
        /// </summary>
        public static string StartMarkerPath(string installsDirectory, string jobId)
        {
            return Path.Combine(installsDirectory, jobId + ".start");
        }

        private static readonly JsonSerializerSettings StatusJsonSettings = new JsonSerializerSettings
        {
            // Compact JSON keeps the helper's frequent status writes small.
            Formatting = Formatting.None,
            NullValueHandling = NullValueHandling.Ignore
        };

        public static void WriteRequest(string path, InstallHelperRequest request)
        {
            WriteJson(path, request, null, true);
        }

        public static InstallHelperRequest ReadRequest(string path)
        {
            return ReadJson<InstallHelperRequest>(path);
        }

        public static void WriteStatus(string path, InstallHelperStatus status)
        {
            if (status == null)
            {
                throw new ArgumentNullException(nameof(status));
            }

            if (status.UpdatedAt == default(DateTimeOffset))
            {
                status.UpdatedAt = DateTimeOffset.Now;
            }

            WriteJson(path, status, StatusJsonSettings, false);
        }

        public static InstallHelperStatus ReadStatus(string path)
        {
            try
            {
                return ReadJson<InstallHelperStatus>(path);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void WriteJson<T>(string path, T value, JsonSerializerSettings settings, bool flushToDisk)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("A file path is required.", nameof(path));
            }

            var fullPath = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonConvert.SerializeObject(value, settings ?? JsonSettings);
            var temporary = fullPath + "." + Guid.NewGuid().ToString("N").Substring(0, 6) + ".tmp";
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(json);
                writer.Flush();
                if (flushToDisk)
                {
                    stream.Flush(true);
                }
            }

            try
            {
                if (File.Exists(fullPath))
                {
                    File.Replace(temporary, fullPath, null);
                }
                else
                {
                    File.Move(temporary, fullPath);
                }
            }
            catch (Exception)
            {
                // File.Replace can be refused briefly while a reader has the
                // target open; a direct overwrite is still valid JSON.
                File.Copy(temporary, fullPath, true);
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception)
                {
                    // Best effort cleanup.
                }
            }
        }

        private static T ReadJson<T>(string path) where T : class
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            for (var attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        var json = reader.ReadToEnd();
                        if (string.IsNullOrWhiteSpace(json))
                        {
                            return null;
                        }

                        return JsonConvert.DeserializeObject<T>(json, JsonSettings);
                    }
                }
                catch (IOException)
                {
                    if (attempt == 3)
                    {
                        throw;
                    }

                    System.Threading.Thread.Sleep(40);
                }
                catch (JsonException)
                {
                    if (attempt == 3)
                    {
                        throw;
                    }

                    System.Threading.Thread.Sleep(40);
                }
            }

            return null;
        }
    }
}
