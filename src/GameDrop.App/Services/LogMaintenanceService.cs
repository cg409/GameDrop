using System;
using System.Collections.Generic;
using System.IO;
using GameDrop.App.Infrastructure;

namespace GameDrop.App.Services
{
    /// <summary>
    /// Snapshot of the GameDrop log folder used by the Settings card.
    /// </summary>
    public sealed class LogFolderSummary
    {
        public int FileCount { get; set; }
        public long TotalBytes { get; set; }
    }

    /// <summary>
    /// Outcome of one clear-logs request. Every file is handled on its own so
    /// a log that is open in another process (for example an installer still
    /// writing output) never prevents the remaining logs from being removed.
    /// </summary>
    public sealed class LogClearResult
    {
        public LogClearResult()
        {
            DeletedFiles = new List<string>();
            FailedFiles = new List<string>();
        }

        public int DeletedCount { get { return DeletedFiles.Count; } }
        public int FailedCount { get { return FailedFiles.Count; } }
        public long DeletedBytes { get; set; }
        public List<string> DeletedFiles { get; private set; }
        public List<string> FailedFiles { get; private set; }
        public bool HasFailures { get { return FailedFiles.Count > 0; } }
    }

    /// <summary>
    /// Reads and clears the text logs GameDrop keeps in its own logs folder:
    /// daily app logs (gamedrop-YYYYMMDD.log) and per-job helper and installer
    /// logs (install-*.log, installer-*.log). Only direct children of the logs
    /// folder are ever touched; downloads, games, settings, the transfer queue
    /// and job state live elsewhere and are left alone.
    /// </summary>
    public sealed class LogMaintenanceService
    {
        private readonly string _logsDirectory;
        private readonly IAppLogger _logger;

        public LogMaintenanceService(string logsDirectory, IAppLogger logger = null)
        {
            if (string.IsNullOrWhiteSpace(logsDirectory))
            {
                throw new ArgumentException("A logs directory is required.", nameof(logsDirectory));
            }

            _logsDirectory = Path.GetFullPath(logsDirectory);
            _logger = logger ?? NullAppLogger.Instance;
        }

        public string LogsDirectory
        {
            get { return _logsDirectory; }
        }

        /// <summary>
        /// Counts the log files and their combined size currently on disk.
        /// Returns an empty summary when the folder is missing or unreadable.
        /// </summary>
        public LogFolderSummary GetSummary()
        {
            var summary = new LogFolderSummary();
            foreach (var file in EnumerateLogFiles())
            {
                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists)
                    {
                        continue;
                    }

                    summary.FileCount++;
                    summary.TotalBytes += info.Length > 0 ? info.Length : 0;
                }
                catch (Exception)
                {
                    // A file can vanish or become unreadable between calls;
                    // it is simply not counted.
                }
            }

            return summary;
        }

        /// <summary>
        /// Deletes every file directly inside the logs folder, best effort
        /// per file. Files that are locked or otherwise cannot be deleted are
        /// reported back instead of failing the whole request.
        /// </summary>
        public LogClearResult ClearAll()
        {
            var result = new LogClearResult();
            foreach (var file in EnumerateLogFiles())
            {
                long length = 0;
                try
                {
                    var info = new FileInfo(file);
                    if (info.Exists)
                    {
                        length = info.Length > 0 ? info.Length : 0;
                    }
                }
                catch (Exception)
                {
                    length = 0;
                }

                try
                {
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                    }

                    if (!File.Exists(file))
                    {
                        result.DeletedFiles.Add(file);
                        result.DeletedBytes += length;
                    }
                    else
                    {
                        result.FailedFiles.Add(file);
                    }
                }
                catch (Exception)
                {
                    // Reported per file through FailedFiles. Deliberately not
                    // logged here: writing an app log right after clearing
                    // would recreate the daily log file immediately.
                    result.FailedFiles.Add(file);
                }
            }

            return result;
        }

        private IEnumerable<string> EnumerateLogFiles()
        {
            try
            {
                if (!Directory.Exists(_logsDirectory))
                {
                    return new string[0];
                }

                return Directory.GetFiles(_logsDirectory);
            }
            catch (Exception exception)
            {
                _logger.Warn("Logs", "The logs folder could not be read.", exception);
                return new string[0];
            }
        }
    }
}
