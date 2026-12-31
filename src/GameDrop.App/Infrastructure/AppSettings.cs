using System;

namespace GameDrop.App.Infrastructure
{
    /// <summary>
    /// Persisted user preferences. Kept deliberately small; everything the app
    /// needs to remember fits in this object.
    /// </summary>
    public sealed class AppSettings
    {
        /// <summary>
        /// Optional custom destination. Null or whitespace means "Automatic":
        /// GameDrop picks a roomy drive whenever a magnet dialog opens.
        /// </summary>
        public string DefaultDownloadFolder { get; set; }

        /// <summary>
        /// True when the user wants GameDrop registered as the per-user
        /// magnet: protocol handler.
        /// </summary>
        public bool MagnetHandlerEnabled { get; set; }

        /// <summary>
        /// True when Auto installation is on: a finished download starts
        /// installing right away (and a repack folder added in Downloaded
        /// files starts installing after confirmation). False (the default)
        /// is Auto installation off: downloads finish quietly, nothing installs
        /// itself, and items wait in Downloaded files until the user presses
        /// Install.
        /// </summary>
        public bool AutoInstallAfterDownload { get; set; }

        /// <summary>
        /// True once the first-run magnet handler question has been answered,
        /// so the prompt is shown at most once.
        /// </summary>
        public bool MagnetHandlerPrompted { get; set; }

        /// <summary>
        /// True once the first-open welcome note has been dismissed. The note
        /// is shown at most once per installation.
        /// </summary>
        public bool FirstOpenNoticeShown { get; set; }

        /// <summary>
        /// True once the first-run notice explaining the pre-enabled defaults
        /// (Auto installation and magnet handling) has been dismissed.
        /// </summary>
        public bool FirstRunDefaultsNoticeShown { get; set; }

        /// <summary>
        /// True when downloads follow the configured start / stop window.
        /// Off means "doesn't care": downloads are never held back.
        /// </summary>
        public bool DownloadScheduleEnabled { get; set; }

        /// <summary>
        /// Optional daily start time in minutes after midnight (0-1439).
        /// Null means no start time. Default is blank on a fresh install.
        /// </summary>
        public int? DownloadStartMinutes { get; set; }

        /// <summary>
        /// Optional daily stop time in minutes after midnight (0-1439).
        /// Null means no stop time. A window can be open-ended or have both
        /// ends; overnight windows (start later than stop) are supported.
        /// </summary>
        public int? DownloadStopMinutes { get; set; }

        /// <summary>
        /// Legacy night-window flag kept only so old settings files can be
        /// migrated to an explicit stop time of 07:00. New saves clear it.
        /// </summary>
        public bool NightTimeDownloadEnabled { get; set; }

        public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    }
}
