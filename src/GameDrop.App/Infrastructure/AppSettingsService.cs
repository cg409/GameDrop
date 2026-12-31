using System;
using System.IO;

namespace GameDrop.App.Infrastructure
{
    public sealed class AppSettingsService
    {
        private readonly string _path;
        private readonly IAppLogger _logger;
        private readonly object _sync = new object();

        public AppSettingsService(string path, IAppLogger logger = null)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("A settings path is required.", nameof(path));
            }

            _path = path;
            _logger = logger ?? NullAppLogger.Instance;
        }

        public AppSettings Load()
        {
            lock (_sync)
            {
                try
                {
                    if (!File.Exists(_path))
                    {
                        return new AppSettings();
                    }

                    var json = File.ReadAllText(_path, System.Text.Encoding.UTF8);
                    var settings = Newtonsoft.Json.JsonConvert.DeserializeObject<AppSettings>(json);
                    return settings ?? new AppSettings();
                }
                catch (Exception exception)
                {
                    _logger.Warn("Settings", "Settings could not be read; defaults will be used.", exception);
                    return new AppSettings();
                }
            }
        }

        public void Save(AppSettings settings)
        {
            if (settings == null)
            {
                throw new ArgumentNullException(nameof(settings));
            }

            lock (_sync)
            {
                var directory = Path.GetDirectoryName(Path.GetFullPath(_path));
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                settings.UpdatedAt = DateTimeOffset.Now;
                var json = Newtonsoft.Json.JsonConvert.SerializeObject(settings, Newtonsoft.Json.Formatting.Indented);
                var temporary = _path + ".tmp";

                File.WriteAllText(temporary, json, new System.Text.UTF8Encoding(false));
                if (File.Exists(_path))
                {
                    File.Replace(temporary, _path, null);
                }
                else
                {
                    File.Move(temporary, _path);
                }
            }
        }
    }
}
