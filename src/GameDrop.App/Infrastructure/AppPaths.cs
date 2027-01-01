using System;
using System.IO;

namespace GameDrop.App.Infrastructure
{
    /// <summary>
    /// Every file GameDrop writes lives under one local data folder:
    /// settings and the transfer queue are plain JSON, torrent metadata and
    /// fast-resume data live in torrent-cache, and logs are text.
    /// </summary>
    public sealed class AppPaths
    {
        public const string DataDirectoryEnvironmentVariable = "GAMEDROP_DATA_DIR";

        public AppPaths(string rootDirectory = null)
        {
            var overrideDirectory = rootDirectory;
            if (string.IsNullOrWhiteSpace(overrideDirectory))
            {
                overrideDirectory = Environment.GetEnvironmentVariable(DataDirectoryEnvironmentVariable);
            }

            if (string.IsNullOrWhiteSpace(overrideDirectory))
            {
                overrideDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "GameDrop");
            }

            RootDirectory = Path.GetFullPath(overrideDirectory);
            LogsDirectory = Path.Combine(RootDirectory, "logs");
            TorrentCacheDirectory = Path.Combine(RootDirectory, "torrent-cache");
            SettingsPath = Path.Combine(RootDirectory, "settings.json");
            DownloadsPath = Path.Combine(RootDirectory, "downloads.json");
            DownloadedFilesPath = Path.Combine(RootDirectory, "downloaded.json");
            SpeedBaselinePath = Path.Combine(RootDirectory, "speed-baseline.json");
            InstallsDirectory = Path.Combine(RootDirectory, "installs");
            EngineCacheDirectory = Path.Combine(RootDirectory, "engine-cache");
            UpdatesDirectory = Path.Combine(RootDirectory, "updates");
        }

        public string RootDirectory { get; private set; }
        public string LogsDirectory { get; private set; }
        public string TorrentCacheDirectory { get; private set; }
        public string SettingsPath { get; private set; }
        public string DownloadsPath { get; private set; }
        public string DownloadedFilesPath { get; private set; }
        public string SpeedBaselinePath { get; private set; }
        public string InstallsDirectory { get; private set; }
        public string EngineCacheDirectory { get; private set; }
        public string UpdatesDirectory { get; private set; }

        public void EnsureCreated()
        {
            Directory.CreateDirectory(RootDirectory);
            Directory.CreateDirectory(LogsDirectory);
            Directory.CreateDirectory(TorrentCacheDirectory);
            Directory.CreateDirectory(InstallsDirectory);
            Directory.CreateDirectory(EngineCacheDirectory);
            Directory.CreateDirectory(UpdatesDirectory);
        }
    }
}
