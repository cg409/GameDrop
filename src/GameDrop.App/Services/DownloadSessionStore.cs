using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using GameDrop.App.Infrastructure;
using Newtonsoft.Json;

namespace GameDrop.App.Services
{
    /// <summary>
    /// One download remembered across app launches. The torrent files and the
    /// fast-resume cache stay on disk; this record only says what to add back to
    /// the engine and which files the user picked.
    /// </summary>
    public sealed class PersistedDownload
    {
        public PersistedDownload()
        {
            SelectedPaths = new List<string>();
            AddedAt = DateTimeOffset.Now;
        }

        public string MagnetUri { get; set; }
        public string Name { get; set; }
        public string InfoHash { get; set; }
        public string SavePath { get; set; }
        public List<string> SelectedPaths { get; set; }
        public DateTimeOffset AddedAt { get; set; }
        public bool Paused { get; set; }

        /// <summary>
        /// True while this download is waiting for the configured schedule,
        /// separately from a manual pause (<see cref="Paused"/>).
        /// </summary>
        public bool Scheduled { get; set; }

        /// <summary>True for a direct HTTP(S) download; false for a torrent.</summary>
        public bool IsDirect { get; set; }

        public bool AutoInstall { get; set; }
        public string InstallPath { get; set; }
        public bool AllowVisualCpp { get; set; }
        public bool AllowDirectX { get; set; }
        public bool UacAcknowledged { get; set; }
        public bool LimitMemoryTo2Gb { get; set; }

        public bool IsUsable()
        {
            if (string.IsNullOrWhiteSpace(SavePath))
            {
                return false;
            }

            if (IsDirect)
            {
                string normalized;
                return DownloadLinkHelper.TryNormalizeHttpUrl(MagnetUri, out normalized);
            }

            return !string.IsNullOrWhiteSpace(MagnetUri)
                || !string.IsNullOrWhiteSpace(InfoHash);
        }
    }

    internal sealed class DownloadSessionState
    {
        public int Version { get; set; }
        public List<PersistedDownload> Downloads { get; set; }
    }

    /// <summary>
    /// Stores the download queue as JSON next to the app database. Writes are
    /// serialized and atomic (temp file + replace) so closing or crashing the
    /// app cannot leave a half-written queue behind.
    /// </summary>
    public sealed class DownloadSessionStore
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

        public DownloadSessionStore(string path, IAppLogger logger)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("A session file path is required.", nameof(path));
            }

            _path = Path.GetFullPath(path);
            _logger = logger ?? NullAppLogger.Instance;
        }

        public string FilePath
        {
            get { return _path; }
        }

        public IReadOnlyList<PersistedDownload> Load()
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
                        "Downloads",
                        "The download queue file was unreadable; using the previous backup copy.");
                    return Sanitize(backup);
                }

                if (File.Exists(_path))
                {
                    PreserveUnreadableCopy();
                }

                return new List<PersistedDownload>();
            }
        }

        public void Save(IEnumerable<PersistedDownload> downloads)
        {
            var records = downloads == null
                ? new List<PersistedDownload>()
                : downloads.Where(item => item != null && item.IsUsable()).ToList();

            lock (_gate)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_path));
                    var state = new DownloadSessionState
                    {
                        Version = CurrentVersion,
                        Downloads = records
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
                            // A locked or unusual file system may not support
                            // File.Replace. Fall back to a copy and keep the
                            // previous contents as a backup manually.
                            _logger.Warn(
                                "Downloads",
                                "The download queue could not be replaced atomically; copying instead.",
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
                        "Downloads",
                        "The download queue could not be saved to '" + _path + "'.",
                        exception);
                }
            }
        }

        private List<PersistedDownload> TryLoadFile(string path)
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
                    return new List<PersistedDownload>();
                }

                var state = JsonConvert.DeserializeObject<DownloadSessionState>(json, JsonSettings);
                if (state == null)
                {
                    return new List<PersistedDownload>();
                }

                return state.Downloads ?? new List<PersistedDownload>();
            }
            catch (Exception exception)
            {
                _logger.Warn(
                    "Downloads",
                    "The download queue file '" + path + "' could not be read.",
                    exception);
                return null;
            }
        }

        private IReadOnlyList<PersistedDownload> Sanitize(IEnumerable<PersistedDownload> records)
        {
            var result = new List<PersistedDownload>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var record in records)
            {
                if (record == null || !record.IsUsable())
                {
                    continue;
                }

                var infoHash = (record.InfoHash ?? string.Empty).Trim();
                var savePath = record.SavePath.Trim();
                var magnet = (record.MagnetUri ?? string.Empty).Trim();
                var isDirect = record.IsDirect;

                if (isDirect)
                {
                    string normalizedUrl;
                    if (!DownloadLinkHelper.TryNormalizeHttpUrl(magnet, out normalizedUrl))
                    {
                        _logger.Warn(
                            "Downloads",
                            "Ignoring a saved direct download with an invalid link.");
                        continue;
                    }

                    magnet = normalizedUrl;
                    infoHash = string.Empty;
                    var directName = string.IsNullOrWhiteSpace(record.Name)
                        ? "download"
                        : record.Name.Trim();
                    var directKey = "direct|" + magnet.ToLowerInvariant()
                        + "|" + Path.GetFullPath(savePath).ToLowerInvariant()
                        + "|" + directName.ToLowerInvariant();
                    if (!seen.Add(directKey))
                    {
                        _logger.Warn(
                            "Downloads",
                            "Ignoring a duplicate saved direct download for " + magnet + ".");
                        continue;
                    }

                    result.Add(new PersistedDownload
                    {
                        MagnetUri = magnet,
                        Name = directName,
                        InfoHash = string.Empty,
                        SavePath = savePath,
                        SelectedPaths = new List<string> { directName },
                        AddedAt = record.AddedAt == default(DateTimeOffset)
                            ? DateTimeOffset.Now
                            : record.AddedAt,
                        Paused = record.Paused,
                        Scheduled = record.Scheduled && !record.Paused,
                        IsDirect = true,
                        AutoInstall = record.AutoInstall,
                        InstallPath = string.IsNullOrWhiteSpace(record.InstallPath)
                            ? null
                            : record.InstallPath.Trim(),
                        AllowVisualCpp = record.AllowVisualCpp,
                        AllowDirectX = record.AllowDirectX,
                        UacAcknowledged = record.UacAcknowledged,
                        LimitMemoryTo2Gb = record.LimitMemoryTo2Gb
                    });
                    continue;
                }

                // MonoTorrent can only register one manager per info hash.
                // Keeping the first record prevents duplicate-manager errors on
                // startup if the queue file ever contains a duplicate.
                if (!string.IsNullOrWhiteSpace(infoHash) && !seen.Add(infoHash))
                {
                    _logger.Warn(
                        "Downloads",
                        "Ignoring a duplicate saved download for " + infoHash + ".");
                    continue;
                }

                var selected = (record.SelectedPaths ?? new List<string>())
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                result.Add(new PersistedDownload
                {
                    MagnetUri = magnet,
                    Name = string.IsNullOrWhiteSpace(record.Name)
                        ? "Torrent download"
                        : record.Name.Trim(),
                    InfoHash = infoHash,
                    SavePath = savePath,
                    SelectedPaths = selected,
                    AddedAt = record.AddedAt == default(DateTimeOffset)
                        ? DateTimeOffset.Now
                        : record.AddedAt,
                    Paused = record.Paused,
                    Scheduled = record.Scheduled && !record.Paused,
                    IsDirect = false,
                    AutoInstall = record.AutoInstall,
                    InstallPath = string.IsNullOrWhiteSpace(record.InstallPath)
                        ? null
                        : record.InstallPath.Trim(),
                    AllowVisualCpp = record.AllowVisualCpp,
                    AllowDirectX = record.AllowDirectX,
                    UacAcknowledged = record.UacAcknowledged,
                    LimitMemoryTo2Gb = record.LimitMemoryTo2Gb
                });
            }

            return result;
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
                    "Downloads",
                    "The unreadable download queue was preserved at '" + preserve + "'.");
            }
            catch (Exception exception)
            {
                _logger.Warn(
                    "Downloads",
                    "The unreadable download queue could not be preserved.",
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
