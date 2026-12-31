using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using GameDrop.App.Infrastructure;
using Newtonsoft.Json;

namespace GameDrop.App.Services
{
    public enum InstallStatus
    {
        None = 0,
        Queued,
        Running,
        Installed,
        Failed,
        Cancelled
    }

    public static class InstallerKinds
    {
        public const string None = "none";
        public const string FitGirl = "fitgirl";
        public const string Inno = "inno";
        public const string Generic = "generic";
    }

    /// <summary>
    /// Where a Downloaded files entry came from: a finished download or a
    /// repack folder the user added by hand.
    /// </summary>
    public static class DownloadSources
    {
        public const string Download = "download";
        public const string Folder = "folder";
    }

    /// <summary>
    /// One completed download remembered by the "Downloaded files" library.
    /// Removing the transfer from the queue does not touch this record, and
    /// removing this record never deletes files from disk.
    /// </summary>
    public sealed class DownloadedItemRecord
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string Source { get; set; }
        public string InfoHash { get; set; }
        public string MagnetUri { get; set; }
        public string SavePath { get; set; }
        public string InstallerPath { get; set; }
        public string InstallerKind { get; set; }
        public bool SilentSupported { get; set; }
        public bool IsFitGirl { get; set; }
        public bool ModernComponents { get; set; }
        public long SizeBytes { get; set; }
        public DateTimeOffset CompletedAt { get; set; }
        public bool AutoInstall { get; set; }
        public string InstallPath { get; set; }
        public bool AllowVisualCpp { get; set; }
        public bool AllowDirectX { get; set; }
        public bool AllowRuntimes { get; set; }
        public bool DependenciesHandled { get; set; }
        public List<RuntimeDependencyStatus> Dependencies { get; set; }
        public bool UacAcknowledged { get; set; }
        public bool LimitMemoryTo2Gb { get; set; }
        public InstallStatus InstallStatus { get; set; }
        public string InstallMessage { get; set; }
        public string InstallPhase { get; set; }
        public string InstallActivity { get; set; }
        public double? InstallProgressPercent { get; set; }
        public long InstallBytesWritten { get; set; }
        public long? InstallTotalBytes { get; set; }
        public double? InstallSpeedBytesPerSecond { get; set; }
        public int? InstallEtaSeconds { get; set; }
        public int InstallElapsedSeconds { get; set; }
        public DateTimeOffset? InstalledAt { get; set; }
        public string LastJobId { get; set; }
        public string InstallerLogPath { get; set; }
        public string HelperLogPath { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    internal sealed class DownloadedLibraryState
    {
        public int Version { get; set; }
        public List<DownloadedItemRecord> Items { get; set; }
    }

    /// <summary>
    /// JSON backing store for the downloaded-games library (downloaded.json).
    /// Writes are serialized and atomic so a crash cannot leave a half-written
    /// list behind; an unreadable file falls back to the backup copy.
    /// </summary>
    public sealed class DownloadedLibraryStore
    {
        private const int CurrentVersion = 1;
        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Ignore
        };

        private readonly string _path;
        private readonly IAppLogger _logger;
        private readonly object _gate = new object();

        public DownloadedLibraryStore(string path, IAppLogger logger)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("A downloaded library file path is required.", nameof(path));
            }

            _path = Path.GetFullPath(path);
            _logger = logger ?? NullAppLogger.Instance;
        }

        public string FilePath
        {
            get { return _path; }
        }

        public IReadOnlyList<DownloadedItemRecord> Load()
        {
            lock (_gate)
            {
                var loaded = TryLoadFile(_path);
                if (loaded != null)
                {
                    return Sanitize(loaded);
                }

                var backup = TryLoadFile(_path + ".bak");
                if (backup != null)
                {
                    _logger.Warn(
                        "Downloaded",
                        "The downloaded files list was unreadable; using the previous backup copy.");
                    return Sanitize(backup);
                }

                if (File.Exists(_path))
                {
                    PreserveUnreadableCopy();
                }

                return new List<DownloadedItemRecord>();
            }
        }

        public void Save(IEnumerable<DownloadedItemRecord> items)
        {
            var records = items == null
                ? new List<DownloadedItemRecord>()
                : items.Where(item => item != null && !string.IsNullOrWhiteSpace(item.Id)).ToList();

            lock (_gate)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_path));
                    var state = new DownloadedLibraryState
                    {
                        Version = CurrentVersion,
                        Items = records
                    };
                    var json = JsonConvert.SerializeObject(state, JsonSettings);
                    var temporary = _path + ".tmp";
                    using (var stream = new FileStream(
                        temporary,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.None))
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                    {
                        writer.Write(json);
                        writer.Flush();
                        stream.Flush(true);
                    }

                    if (File.Exists(_path))
                    {
                        var backup = _path + ".bak";
                        try
                        {
                            if (File.Exists(backup))
                            {
                                File.Delete(backup);
                            }

                            File.Replace(temporary, _path, backup);
                            return;
                        }
                        catch (Exception exception)
                        {
                            _logger.Warn(
                                "Downloaded",
                                "The downloaded files list could not be replaced atomically; copying instead.",
                                exception);
                            TryCopy(_path, backup);
                        }
                    }

                    File.Copy(temporary, _path, true);
                    File.Delete(temporary);
                }
                catch (Exception exception)
                {
                    _logger.Error(
                        "Downloaded",
                        "The downloaded files list could not be saved to '" + _path + "'.",
                        exception);
                }
            }
        }

        private List<DownloadedItemRecord> TryLoadFile(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return null;
                }

                var json = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return new List<DownloadedItemRecord>();
                }

                var state = JsonConvert.DeserializeObject<DownloadedLibraryState>(json, JsonSettings);
                if (state == null)
                {
                    return new List<DownloadedItemRecord>();
                }

                return state.Items ?? new List<DownloadedItemRecord>();
            }
            catch (Exception exception)
            {
                _logger.Warn(
                    "Downloaded",
                    "The downloaded files list '" + path + "' could not be read.",
                    exception);
                return null;
            }
        }

        private static List<DownloadedItemRecord> Sanitize(IEnumerable<DownloadedItemRecord> records)
        {
            var result = new List<DownloadedItemRecord>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var record in records)
            {
                if (record == null || string.IsNullOrWhiteSpace(record.Id))
                {
                    continue;
                }

                var id = record.Id.Trim();
                if (!seen.Add(id))
                {
                    continue;
                }

                if (!Enum.IsDefined(typeof(InstallStatus), record.InstallStatus))
                {
                    record.InstallStatus = InstallStatus.None;
                }

                record.Id = id;
                record.Title = string.IsNullOrWhiteSpace(record.Title)
                    ? "Downloaded game"
                    : record.Title.Trim();
                record.Source = SanitizeSource(record.Source);
                record.SavePath = (record.SavePath ?? string.Empty).Trim();
                record.InstallerPath = string.IsNullOrWhiteSpace(record.InstallerPath)
                    ? null
                    : record.InstallerPath.Trim();
                record.InstallerKind = string.IsNullOrWhiteSpace(record.InstallerKind)
                    ? InstallerKinds.None
                    : record.InstallerKind.Trim().ToLowerInvariant();
                record.InstallPath = string.IsNullOrWhiteSpace(record.InstallPath)
                    ? null
                    : record.InstallPath.Trim();
                record.InstallMessage = string.IsNullOrWhiteSpace(record.InstallMessage)
                    ? null
                    : record.InstallMessage.Trim();
                record.LastJobId = string.IsNullOrWhiteSpace(record.LastJobId)
                    ? null
                    : record.LastJobId.Trim();
                record.InstallerLogPath = string.IsNullOrWhiteSpace(record.InstallerLogPath)
                    ? null
                    : record.InstallerLogPath.Trim();
                record.HelperLogPath = string.IsNullOrWhiteSpace(record.HelperLogPath)
                    ? null
                    : record.HelperLogPath.Trim();
                if (record.CompletedAt == default(DateTimeOffset))
                {
                    record.CompletedAt = DateTimeOffset.Now;
                }

                if (record.UpdatedAt == default(DateTimeOffset))
                {
                    record.UpdatedAt = record.CompletedAt;
                }

                SanitizeProgress(record);
                record.Dependencies = SanitizeDependencies(record.Dependencies);
                result.Add(record);
            }

            return result;
        }

        private static List<RuntimeDependencyStatus> SanitizeDependencies(IEnumerable<RuntimeDependencyStatus> dependencies)
        {
            if (dependencies == null)
            {
                return null;
            }

            var result = new List<RuntimeDependencyStatus>();
            foreach (var item in dependencies)
            {
                if (item == null || result.Count >= 64)
                {
                    continue;
                }

                var label = (item.Label ?? string.Empty).Trim();
                var id = (item.Id ?? string.Empty).Trim();
                if (label.Length == 0)
                {
                    label = id.Length > 0 ? id : "Runtime";
                }

                if (id.Length == 0)
                {
                    id = label;
                }

                var state = (item.State ?? string.Empty).Trim().ToLowerInvariant();
                if (state != RuntimeDependencyStates.Pending
                    && state != RuntimeDependencyStates.Installed
                    && state != RuntimeDependencyStates.Skipped
                    && state != RuntimeDependencyStates.Downloading
                    && state != RuntimeDependencyStates.Installing
                    && state != RuntimeDependencyStates.Completed
                    && state != RuntimeDependencyStates.Failed
                    && state != RuntimeDependencyStates.Cancelled)
                {
                    state = RuntimeDependencyStates.Pending;
                }

                double? progress = null;
                if (item.ProgressPercent.HasValue
                    && !double.IsNaN(item.ProgressPercent.Value)
                    && !double.IsInfinity(item.ProgressPercent.Value))
                {
                    progress = Math.Max(0d, Math.Min(100d, item.ProgressPercent.Value));
                }

                result.Add(new RuntimeDependencyStatus
                {
                    Id = id,
                    Label = label,
                    Kind = string.IsNullOrWhiteSpace(item.Kind) ? null : item.Kind.Trim(),
                    PackageId = string.IsNullOrWhiteSpace(item.PackageId) ? null : item.PackageId.Trim(),
                    State = state,
                    Message = string.IsNullOrWhiteSpace(item.Message) ? null : item.Message.Trim(),
                    ProgressPercent = progress
                });
            }

            return result.Count == 0 ? null : result;
        }

        private static string SanitizeSource(string value)
        {
            var source = (value ?? string.Empty).Trim().ToLowerInvariant();
            if (source == DownloadSources.Folder)
            {
                return DownloadSources.Folder;
            }

            return DownloadSources.Download;
        }

        private static void SanitizeProgress(DownloadedItemRecord record)
        {
            if (record.InstallStatus != InstallStatus.Running)
            {
                record.InstallPhase = null;
                record.InstallActivity = null;
                record.InstallProgressPercent = null;
                record.InstallBytesWritten = 0;
                record.InstallTotalBytes = null;
                record.InstallSpeedBytesPerSecond = null;
                record.InstallEtaSeconds = null;
                record.InstallElapsedSeconds = 0;
                return;
            }

            var phase = (record.InstallPhase ?? string.Empty).Trim().ToLowerInvariant();
            record.InstallPhase = phase == InstallPhases.Starting
                || phase == InstallPhases.Installing
                || phase == InstallPhases.Extracting
                || phase == InstallPhases.Checking
                || phase == InstallPhases.Runtimes
                || phase == InstallPhases.Dependencies
                || phase == InstallPhases.Finalizing
                || phase == InstallPhases.Cancelling
                    ? phase
                    : null;
            record.InstallActivity = string.IsNullOrWhiteSpace(record.InstallActivity)
                ? null
                : record.InstallActivity.Trim();

            if (record.InstallProgressPercent.HasValue)
            {
                var percent = record.InstallProgressPercent.Value;
                if (double.IsNaN(percent) || double.IsInfinity(percent))
                {
                    record.InstallProgressPercent = null;
                }
                else
                {
                    record.InstallProgressPercent = Math.Max(0d, Math.Min(100d, percent));
                }
            }

            if (record.InstallBytesWritten < 0)
            {
                record.InstallBytesWritten = 0;
            }

            if (record.InstallTotalBytes.HasValue && record.InstallTotalBytes.Value < 0)
            {
                record.InstallTotalBytes = null;
            }

            if (record.InstallSpeedBytesPerSecond.HasValue)
            {
                var speed = record.InstallSpeedBytesPerSecond.Value;
                record.InstallSpeedBytesPerSecond = double.IsNaN(speed) || double.IsInfinity(speed) || speed < 0
                    ? (double?)null
                    : speed;
            }

            if (record.InstallEtaSeconds.HasValue && record.InstallEtaSeconds.Value < 0)
            {
                record.InstallEtaSeconds = null;
            }

            if (record.InstallElapsedSeconds < 0)
            {
                record.InstallElapsedSeconds = 0;
            }
        }

        private void PreserveUnreadableCopy()
        {
            try
            {
                var preserve = _path
                    + ".corrupt-"
                    + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Copy(_path, preserve, true);
                _logger.Warn(
                    "Downloaded",
                    "The unreadable downloaded files list was preserved at '" + preserve + "'.");
            }
            catch (Exception exception)
            {
                _logger.Warn(
                    "Downloaded",
                    "The unreadable downloaded files list could not be preserved.",
                    exception);
            }
        }

        private static void TryCopy(string source, string destination)
        {
            try
            {
                File.Copy(source, destination, true);
            }
            catch
            {
                // The backup is best effort; the main file is still written.
            }
        }
    }
}
