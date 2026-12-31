using System;
using System.IO;
using GameDrop.App.Services;

namespace GameDrop.App.Infrastructure
{
    /// <summary>
    /// Observable, persisted user preferences. Saving is best-effort: a
    /// failure is logged and the app keeps running with the in-memory value.
    /// </summary>
    public sealed class UserPreferencesService : ObservableObject
    {
        private readonly AppSettingsService _settingsService;
        private readonly IAppLogger _logger;
        private AppSettings _settings;

        public UserPreferencesService(
            AppSettingsService settingsService,
            IAppLogger logger)
        {
            if (settingsService == null)
            {
                throw new ArgumentNullException(nameof(settingsService));
            }

            _settingsService = settingsService;
            _logger = logger ?? NullAppLogger.Instance;
            _settings = _settingsService.Load() ?? new AppSettings();
            MigrateLegacyNightWindow();
        }

        /// <summary>
        /// Older builds stored a separate "night time download" flag that
        /// always meant 12:00 AM - 7:00 AM and cleared the custom start time.
        /// Migrate it to an explicit stop time of 07:00 with no start time.
        /// </summary>
        private void MigrateLegacyNightWindow()
        {
            if (!_settings.NightTimeDownloadEnabled)
            {
                return;
            }

            _settings.NightTimeDownloadEnabled = false;
            _settings.DownloadStartMinutes = null;
            _settings.DownloadStopMinutes = DownloadSchedule.NightEndMinutes;
            try
            {
                _settingsService.Save(_settings);
            }
            catch (Exception exception)
            {
                _logger.Warn("Settings", "The legacy night download window could not be migrated.", exception);
            }
        }

        public event EventHandler PreferencesChanged;

        /// <summary>
        /// Custom default download folder, or null/empty for Automatic.
        /// </summary>
        public string DefaultDownloadFolder
        {
            get
            {
                return string.IsNullOrWhiteSpace(_settings.DefaultDownloadFolder)
                    ? null
                    : _settings.DefaultDownloadFolder.Trim();
            }
            set
            {
                var next = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                try
                {
                    if (next != null)
                    {
                        next = Path.GetFullPath(next);
                    }
                }
                catch
                {
                    // Keep the raw text; starting the download will report a
                    // meaningful folder error if the path is unusable.
                }

                if (string.Equals(_settings.DefaultDownloadFolder, next, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _settings.DefaultDownloadFolder = next;
                OnPropertyChanged();
                OnPropertyChanged("HasCustomDownloadFolder");
                Save();
            }
        }

        public bool HasCustomDownloadFolder
        {
            get { return !string.IsNullOrWhiteSpace(_settings.DefaultDownloadFolder); }
        }

        /// <summary>
        /// Global Auto installation switch. True (On) = install right after a
        /// download finishes (and when a repack folder is added). False (Off)
        /// = nothing installs itself; items wait in Downloaded files until the
        /// user starts the installation there. New downloads capture the
        /// switch when they start.
        /// </summary>
        public bool AutoInstallAfterDownload
        {
            get { return _settings.AutoInstallAfterDownload; }
            set
            {
                if (_settings.AutoInstallAfterDownload == value)
                {
                    return;
                }

                _settings.AutoInstallAfterDownload = value;
                OnPropertyChanged();
                Save();
            }
        }

        /// <summary>
        /// True when GameDrop should be registered as the magnet: handler.
        /// Registration is performed by the caller so a failed registry write
        /// never leaves the preference out of sync with Windows.
        /// </summary>
        public bool MagnetHandlerEnabled
        {
            get { return _settings.MagnetHandlerEnabled; }
            set
            {
                if (_settings.MagnetHandlerEnabled == value)
                {
                    return;
                }

                _settings.MagnetHandlerEnabled = value;
                OnPropertyChanged();
                Save();
            }
        }

        /// <summary>
        /// True when downloads must wait for the configured schedule window.
        /// </summary>
        public bool DownloadScheduleEnabled
        {
            get { return _settings.DownloadScheduleEnabled; }
            set
            {
                if (_settings.DownloadScheduleEnabled == value)
                {
                    return;
                }

                _settings.DownloadScheduleEnabled = value;
                OnPropertyChanged();
                Save();
            }
        }

        /// <summary>
        /// Optional daily start time in minutes after midnight (0-1439).
        /// Null means no start time was chosen.
        /// </summary>
        public int? DownloadStartMinutes
        {
            get { return NormalizeMinutes(_settings.DownloadStartMinutes); }
            set
            {
                var next = NormalizeMinutes(value);
                if (_settings.DownloadStartMinutes == next)
                {
                    return;
                }

                _settings.DownloadStartMinutes = next;
                OnPropertyChanged();
                OnPropertyChanged("HasDownloadStartTime");
                Save();
            }
        }

        /// <summary>
        /// Optional daily stop time in minutes after midnight (0-1439).
        /// Null means no stop time was chosen.
        /// </summary>
        public int? DownloadStopMinutes
        {
            get { return NormalizeMinutes(_settings.DownloadStopMinutes); }
            set
            {
                var next = NormalizeMinutes(value);
                if (_settings.DownloadStopMinutes == next)
                {
                    return;
                }

                _settings.DownloadStopMinutes = next;
                OnPropertyChanged();
                OnPropertyChanged("HasDownloadStopTime");
                Save();
            }
        }

        public bool HasDownloadStartTime
        {
            get { return DownloadStartMinutes.HasValue; }
        }

        public bool HasDownloadStopTime
        {
            get { return DownloadStopMinutes.HasValue; }
        }

        private static int? NormalizeMinutes(int? minutes)
        {
            if (!minutes.HasValue)
            {
                return null;
            }

            var value = minutes.Value;
            return value < 0 || value > 1439 ? (int?)null : value;
        }

        /// <summary>
        /// True once the first-run magnet handler question has been answered.
        /// </summary>
        public bool MagnetHandlerPrompted
        {
            get { return _settings.MagnetHandlerPrompted; }
        }

        /// <summary>
        /// True once the first-open welcome note has been shown and dismissed.
        /// </summary>
        public bool FirstOpenNoticeShown
        {
            get { return _settings.FirstOpenNoticeShown; }
        }

        /// <summary>
        /// True once the first-run notice about the pre-enabled defaults has
        /// been shown and dismissed.
        /// </summary>
        public bool FirstRunDefaultsNoticeShown
        {
            get { return _settings.FirstRunDefaultsNoticeShown; }
        }

        /// <summary>
        /// Turns on the first-run defaults on a fresh install: Auto
        /// installation and magnet handling are enabled right away, and the
        /// old first-run prompts are marked as handled so the app shows one
        /// clear notice instead. Saved in a single write. Returns true when
        /// anything changed.
        /// </summary>
        public bool ApplyFirstRunDefaults()
        {
            var changed = false;
            if (!_settings.AutoInstallAfterDownload)
            {
                _settings.AutoInstallAfterDownload = true;
                changed = true;
            }

            if (!_settings.MagnetHandlerEnabled)
            {
                _settings.MagnetHandlerEnabled = true;
                changed = true;
            }

            if (!_settings.MagnetHandlerPrompted)
            {
                _settings.MagnetHandlerPrompted = true;
                changed = true;
            }

            if (!_settings.FirstOpenNoticeShown)
            {
                _settings.FirstOpenNoticeShown = true;
                changed = true;
            }

            if (!changed)
            {
                return false;
            }

            OnPropertyChanged("AutoInstallAfterDownload");
            OnPropertyChanged("MagnetHandlerEnabled");
            OnPropertyChanged("MagnetHandlerPrompted");
            OnPropertyChanged("FirstOpenNoticeShown");
            Save();
            return true;
        }

        /// <summary>
        /// Remembers that the first-run notice explaining the pre-enabled
        /// defaults was dismissed, so it is never shown twice for the same
        /// fresh install.
        /// </summary>
        public void MarkFirstRunDefaultsNoticeShown()
        {
            if (_settings.FirstRunDefaultsNoticeShown)
            {
                return;
            }

            _settings.FirstRunDefaultsNoticeShown = true;
            OnPropertyChanged("FirstRunDefaultsNoticeShown");
            Save();
        }

        /// <summary>
        /// Persists the first-open note flag in one write so the note is
        /// never repeated after the user dismisses it.
        /// </summary>
        public void MarkFirstOpenNoticeShown()
        {
            if (_settings.FirstOpenNoticeShown)
            {
                return;
            }

            _settings.FirstOpenNoticeShown = true;
            OnPropertyChanged("FirstOpenNoticeShown");
            Save();
        }

        /// <summary>
        /// Persists the first-run answer in a single write, so the prompt is
        /// never repeated even if the app closes immediately afterwards.
        /// </summary>
        public void SaveMagnetChoice(bool enabled)
        {
            _settings.MagnetHandlerPrompted = true;
            _settings.MagnetHandlerEnabled = enabled;
            OnPropertyChanged("MagnetHandlerEnabled");
            OnPropertyChanged("MagnetHandlerPrompted");
            Save();
        }

        public DateTimeOffset LastSaved
        {
            get { return _settings.UpdatedAt; }
        }

        public void Save()
        {
            try
            {
                _settingsService.Save(_settings);
                OnPropertyChanged("LastSaved");
                var handler = PreferencesChanged;
                if (handler != null)
                {
                    handler(this, EventArgs.Empty);
                }
            }
            catch (Exception exception)
            {
                _logger.Warn("Settings", "Preferences could not be saved.", exception);
            }
        }
    }
}
