using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using GameDrop.App.Infrastructure;
using GameDrop.App.Services;

namespace GameDrop.App.ViewModels
{
    /// <summary>
    /// Presentation wrapper for one entry in the Downloaded files library.
    /// The underlying record is mutated by DownloadedFilesViewModel and then
    /// <see cref="Refresh"/> raises every computed property. Installation
    /// progress is smoothed by an <see cref="InstallProgressAnimator"/> that
    /// the library ticks on a short UI timer, so the bar, percentage and ETA
    /// keep moving between helper updates.
    /// </summary>
    public sealed class DownloadedItemViewModel : ObservableObject
    {
        private readonly InstallProgressAnimator _progress = new InstallProgressAnimator();

        public DownloadedItemViewModel(DownloadedItemRecord record)
        {
            Record = record ?? throw new ArgumentNullException(nameof(record));
            var now = DateTime.UtcNow;
            _progress.Reset(now);
            SyncProgress(now);
        }

        public DownloadedItemRecord Record { get; private set; }

        public string Id { get { return Record.Id; } }
        public string Title { get { return Record.Title; } }
        public string SavePath { get { return Record.SavePath; } }
        public string InstallerPath { get { return Record.InstallerPath; } }
        public string InstallerKind { get { return Record.InstallerKind; } }
        public bool IsFitGirl { get { return Record.IsFitGirl; } }
        public bool ModernComponents { get { return Record.ModernComponents; } }
        public bool SilentSupported { get { return Record.SilentSupported; } }
        public InstallStatus Status { get { return Record.InstallStatus; } }

        /// <summary>
        /// True when this item will be installed by the bundled FitGirl
        /// install engine rather than the silent Inno Setup fallback.
        /// </summary>
        public bool UsesEngine
        {
            get { return Record.IsFitGirl && Record.SilentSupported && InstallEngine.IsAvailable; }
        }

        public bool IsAddedFolder
        {
            get
            {
                return string.Equals(Record.Source, DownloadSources.Folder, StringComparison.OrdinalIgnoreCase);
            }
        }

        public bool HasInstaller
        {
            get
            {
                if (string.IsNullOrWhiteSpace(Record.InstallerPath))
                {
                    return false;
                }

                try
                {
                    return File.Exists(Record.InstallerPath);
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        public bool IsQueued
        {
            get { return Record.InstallStatus == InstallStatus.Queued; }
        }

        public bool IsRunning
        {
            get { return Record.InstallStatus == InstallStatus.Running; }
        }

        public bool IsBusy
        {
            get
            {
                return Record.InstallStatus == InstallStatus.Running
                    || Record.InstallStatus == InstallStatus.Queued;
            }
        }

        public bool IsInstalled
        {
            get { return Record.InstallStatus == InstallStatus.Installed; }
        }

        public bool CanInstall
        {
            get { return SilentSupported && HasInstaller && !IsBusy && !IsInstalled; }
        }

        public bool ShowInstallButton
        {
            get { return CanInstall; }
        }

        /// <summary>
        /// True once an installation finished and a recorded install folder
        /// exists. Installed cards offer Play instead of another Install.
        /// </summary>
        public bool CanPlay
        {
            get
            {
                return IsInstalled
                    && !IsBusy
                    && !string.IsNullOrWhiteSpace(Record.InstallPath);
            }
        }

        public bool ShowPlayButton
        {
            get { return CanPlay; }
        }

        public string PlayButtonText
        {
            get { return "Play"; }
        }

        public bool CanRemove
        {
            get { return !IsBusy; }
        }

        public bool CanRunInstaller
        {
            get { return HasInstaller && !IsBusy; }
        }

        public bool ShowLegacyNotice
        {
            get
            {
                return !IsBusy
                    && Record.IsFitGirl
                    && Record.SilentSupported
                    && !Record.ModernComponents
                    && !UsesEngine;
            }
        }

        public bool HasLog
        {
            get { return !string.IsNullOrWhiteSpace(LogPath); }
        }

        public string LogPath
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Record.InstallerLogPath) && File.Exists(Record.InstallerLogPath))
                {
                    return Record.InstallerLogPath;
                }

                if (!string.IsNullOrWhiteSpace(Record.HelperLogPath) && File.Exists(Record.HelperLogPath))
                {
                    return Record.HelperLogPath;
                }

                return null;
            }
        }

        public string StatusText
        {
            get
            {
                switch (Record.InstallStatus)
                {
                    case InstallStatus.Queued:
                        return "Install queued";
                    case InstallStatus.Running:
                        return "Installing";
                    case InstallStatus.Installed:
                        return "Installed";
                    case InstallStatus.Failed:
                        return "Install failed";
                    case InstallStatus.Cancelled:
                        return "Install cancelled";
                    default:
                        return IsAddedFolder ? "Added folder" : "Downloaded";
                }
            }
        }

        public StatusTone StatusTone
        {
            get
            {
                switch (Record.InstallStatus)
                {
                    case InstallStatus.Installed:
                        return StatusTone.Good;
                    case InstallStatus.Failed:
                        return StatusTone.Danger;
                    case InstallStatus.Cancelled:
                        return StatusTone.Warning;
                    case InstallStatus.Queued:
                    case InstallStatus.Running:
                        return StatusTone.Info;
                    default:
                        return StatusTone.Neutral;
                }
            }
        }

        public string InstallButtonText
        {
            get
            {
                switch (Record.InstallStatus)
                {
                    case InstallStatus.Failed:
                        return "Retry install…";
                    case InstallStatus.Installed:
                        return "Play";
                    default:
                        return "Install…";
                }
            }
        }

        public string InstallerKindText
        {
            get
            {
                switch ((Record.InstallerKind ?? InstallerKinds.None).ToLowerInvariant())
                {
                    case InstallerKinds.FitGirl:
                        if (UsesEngine)
                        {
                            return "FitGirl repack · fast engine";
                        }

                        return Record.ModernComponents
                            ? "FitGirl repack"
                            : "FitGirl repack · bundled redistributables";
                    case InstallerKinds.Inno:
                        return "Inno Setup installer";
                    case InstallerKinds.Generic:
                        return "Installer";
                    default:
                        return "No installer found";
                }
            }
        }

        public string MetaText
        {
            get
            {
                var size = Record.SizeBytes > 0 ? Formatters.Bytes(Record.SizeBytes) : "size unknown";
                var completed = Record.CompletedAt == default(DateTimeOffset)
                    ? "date unknown"
                    : Record.CompletedAt.ToString("d MMM yyyy");
                return size + "  ·  " + (IsAddedFolder ? "added " + completed : completed) + "  ·  " + InstallerKindText;
            }
        }

        public string StatusDetail
        {
            get
            {
                if (IsBusy)
                {
                    return string.Empty;
                }

                if (!string.IsNullOrWhiteSpace(Record.InstallMessage))
                {
                    return Record.InstallMessage;
                }

                switch (Record.InstallStatus)
                {
                    case InstallStatus.Installed:
                        return "Installation finished successfully.";
                    case InstallStatus.Failed:
                        return "The last installation attempt did not finish. Press Retry install to try again.";
                    case InstallStatus.Cancelled:
                        return "The last installation was cancelled. Press Install to try again.";
                    default:
                        return SilentSupported && HasInstaller
                            ? "Press Install to choose the install folder and start the installation."
                            : "No silent installer was recognized. Use Run installer or open the folder.";
                }
            }
        }

        public bool ShowStatusDetail
        {
            get
            {
                if (IsBusy)
                {
                    return false;
                }

                return Record.InstallStatus != InstallStatus.None
                    || !string.IsNullOrWhiteSpace(Record.InstallMessage)
                    || (SilentSupported && HasInstaller);
            }
        }

        public string PlanText
        {
            get
            {
                if (IsInstalled && string.IsNullOrWhiteSpace(Record.InstallPath))
                {
                    return "Installation finished on this PC.";
                }

                if (string.IsNullOrWhiteSpace(Record.InstallPath))
                {
                    if (!HasInstaller)
                    {
                        return IsAddedFolder
                            ? "No installer was found in this folder. Open the folder to see what it contains, or remove it from the list."
                            : "No installer was found in the download folder. Open the folder to check what was downloaded.";
                    }

                    return SilentSupported
                        ? "No install plan saved yet. Press Install to pick a folder and start the installation."
                        : "This item has no recognized silent installer. Use Run installer to run it yourself.";
                }

                var text = (IsInstalled ? "Installed in " : "Install to ") + Record.InstallPath;
                if (Record.IsFitGirl)
                {
                    if (UsesEngine)
                    {
                        var runtimes = Record.AllowVisualCpp && Record.AllowDirectX;
                        text += runtimes
                            ? "  ·  Visual C++ and DirectX allowed"
                            : "  ·  Visual C++ and DirectX skipped";
                    }
                    else if (Record.ModernComponents)
                    {
                        text += "  ·  Visual C++ " + (Record.AllowVisualCpp ? "allowed" : "skipped")
                            + "  ·  DirectX " + (Record.AllowDirectX ? "allowed" : "skipped");
                    }
                    else
                    {
                        text += "  ·  Visual C++ and DirectX are handled by the repack";
                    }
                }

                return text;
            }
        }

        public bool ShowPlan
        {
            get
            {
                // While an installation is active the card shows the live
                // progress block only. The saved plan ("Install to … · Visual
                // C++ and DirectX allowed") and the runtime-dependency block
                // are install-time clutter there, so they stay hidden until the
                // installation finishes or stops.
                return !IsBusy && (HasInstaller || !string.IsNullOrWhiteSpace(Record.InstallPath));
            }
        }

        public string LegacyNoticeText
        {
            get
            {
                return "This FitGirl repack always downloads and installs its bundled Visual C++ and DirectX redistributables during setup. Those downloads are controlled by the installer and cannot be skipped in GameDrop.";
            }
        }

        // ===== Live install progress =====

        public bool ShowInstallProgress
        {
            get { return IsBusy; }
        }

        public string InstallPhaseText
        {
            get
            {
                if (IsBusy && !string.IsNullOrWhiteSpace(Record.InstallMessage))
                {
                    return Record.InstallMessage;
                }

                switch ((Record.InstallPhase ?? string.Empty).Trim().ToLowerInvariant())
                {
                    case InstallPhases.Installing:
                        return "Installing files…";
                    case InstallPhases.Extracting:
                        return "Extracting game data (FitGirl repack)…";
                    case InstallPhases.Checking:
                        return "Checking installed files…";
                    case InstallPhases.Runtimes:
                        return "Installing runtimes…";
                    case InstallPhases.Dependencies:
                        return "Installing required runtimes…";
                    case InstallPhases.Finalizing:
                        return "Finishing the installation…";
                    case InstallPhases.Cancelling:
                        return "Cancelling the installation…";
                    default:
                        return IsQueued ? "Waiting to start the installer…" : "Starting the installer…";
                }
            }
        }

        public string InstallActivityText
        {
            get { return Record.InstallActivity ?? string.Empty; }
        }

        public string InstallBytesText
        {
            get
            {
                var written = Record.InstallBytesWritten < 0 ? 0 : Record.InstallBytesWritten;
                var total = Record.InstallTotalBytes;
                if (total.HasValue && total.Value > 0)
                {
                    return Formatters.Bytes(written) + " / " + Formatters.Bytes(total.Value);
                }

                return Formatters.Bytes(written) + " written";
            }
        }

        public string InstallSpeedText
        {
            get
            {
                var speed = Record.InstallSpeedBytesPerSecond;
                if (!IsRunning || !speed.HasValue || speed.Value <= 0d)
                {
                    return string.Empty;
                }

                return Formatters.Speed(speed.Value);
            }
        }

        public bool ShowInstallSpeed
        {
            get { return IsRunning && !string.IsNullOrEmpty(InstallSpeedText); }
        }

        public string InstallEtaText
        {
            get
            {
                if (!IsRunning)
                {
                    return string.Empty;
                }

                var now = DateTime.UtcNow;
                var eta = _progress.EtaSecondsRemaining(now);
                if (_progress.IsProgressStalled(now))
                {
                    return "Still working…";
                }

                if (eta.HasValue && eta.Value > 0)
                {
                    return "ETA " + FormatEta(eta.Value);
                }

                if (eta.HasValue && !_progress.HasRejectedEtaSpike)
                {
                    return "ETA " + FormatEta(eta.Value);
                }

                switch (_progress.Phase)
                {
                    case InstallPhases.Checking:
                    case InstallPhases.Runtimes:
                    case InstallPhases.Dependencies:
                    case InstallPhases.Finalizing:
                        return "Almost done";
                    case InstallPhases.Cancelling:
                        return "Stopping…";
                    default:
                        return "Estimating ETA…";
                }
            }
        }

        /// <summary>
        /// Calm reassurance shown only when the installer is in a file-writing
        /// phase and has reported no forward progress for a while.
        /// </summary>
        public bool ShowInstallReassurance
        {
            get { return IsRunning && _progress.IsProgressStalled(DateTime.UtcNow); }
        }

        public string InstallReassuranceText
        {
            get
            {
                return "Still working — some steps pause while files are unpacked. This is normal for large repacks; keep GameDrop open and there is no need to restart.";
            }
        }

        public string InstallElapsedText
        {
            get
            {
                var total = Math.Max(0, Record.InstallElapsedSeconds);
                var hours = total / 3600;
                var minutes = (total % 3600) / 60;
                var seconds = total % 60;
                return hours > 0
                    ? string.Format(CultureInfo.InvariantCulture, "Elapsed {0}:{1:00}:{2:00}", hours, minutes, seconds)
                    : string.Format(CultureInfo.InvariantCulture, "Elapsed {0}:{1:00}", minutes, seconds);
            }
        }

        public bool ShowInstallMetrics
        {
            get { return IsRunning; }
        }

        /// <summary>
        /// Smoothed progress shown by the determinate bar and the percentage
        /// label. Always advances while an installation is active.
        /// </summary>
        public double InstallProgressValue
        {
            get
            {
                var percent = _progress.Displayed;
                if (double.IsNaN(percent) || double.IsInfinity(percent))
                {
                    return 0d;
                }

                return Math.Max(0d, Math.Min(100d, percent));
            }
        }

        /// <summary>
        /// The bar is always determinate: the animator keeps it moving even
        /// when the installer reports no numeric percentage.
        /// </summary>
        public bool InstallProgressIndeterminate
        {
            get { return false; }
        }

        public string InstallPercentText
        {
            get
            {
                if (!IsBusy)
                {
                    return string.Empty;
                }

                var value = Math.Max(0d, Math.Min(100d, _progress.Displayed));
                return value.ToString("0.0", CultureInfo.InvariantCulture) + "%";
            }
        }

        public bool ShowInstallPercent
        {
            get { return IsBusy; }
        }

        // ===== Cancel =====

        public bool IsCancelling
        {
            get
            {
                return IsBusy
                    && string.Equals(
                        (Record.InstallPhase ?? string.Empty).Trim(),
                        InstallPhases.Cancelling,
                        StringComparison.OrdinalIgnoreCase);
            }
        }

        public bool ShowCancelButton
        {
            get { return IsBusy; }
        }

        public bool CanCancel
        {
            get { return IsBusy && !IsCancelling; }
        }

        public string CancelButtonText
        {
            get { return IsCancelling ? "Cancelling…" : "Cancel"; }
        }

        public string InstallTargetText
        {
            get
            {
                return string.IsNullOrWhiteSpace(Record.InstallPath)
                    ? string.Empty
                    : "Install folder: " + Record.InstallPath;
            }
        }

        public bool ShowInstallTarget
        {
            get { return IsBusy && !string.IsNullOrWhiteSpace(Record.InstallPath); }
        }

        // ===== Runtime dependencies (DirectX / Visual C++ / .NET) =====

        /// <summary>
        /// One row per detected runtime requirement: whether this PC already
        /// had it, whether it was skipped in the options, or the download /
        /// install state reported by the elevated helper.
        /// </summary>
        public IReadOnlyList<RuntimeDependencyRow> Dependencies
        {
            get
            {
                var items = Record.Dependencies;
                if (items == null || items.Count == 0)
                {
                    return new RuntimeDependencyRow[0];
                }

                var rows = new List<RuntimeDependencyRow>(items.Count);
                foreach (var item in items)
                {
                    if (item != null)
                    {
                        rows.Add(RuntimeDependencyRow.From(item));
                    }
                }

                return rows;
            }
        }

        public bool ShowDependencies
        {
            get
            {
                // Hidden while installing: the RUNTIME DEPENDENCIES block
                // ("Already installed on this PC." / "Already on this PC")
                // is diagnostic clutter during an active installation and
                // returns with the idle/finished card.
                return !IsBusy && Record.Dependencies != null && Record.Dependencies.Count > 0;
            }
        }

        /// <summary>
        /// Resets the smoothing for a fresh installation (new run, retry,
        /// resume or cancellation) and refreshes the progress visuals.
        /// </summary>
        public void ResetProgressAnimation()
        {
            _progress.Reset(DateTime.UtcNow);
            RaiseProgressVisuals();
        }

        /// <summary>
        /// Advances the progress animation. Called about every 100 ms by
        /// DownloadedFilesViewModel while any item is installing. It only
        /// ticks the animator and raises the animated visuals; it never
        /// changes the underlying record.
        /// </summary>
        public void TickProgress(DateTime utcNow)
        {
            if (!IsBusy)
            {
                return;
            }

            _progress.Tick(utcNow);
            RaiseProgressVisuals();
        }

        public void Refresh()
        {
            SyncProgress(DateTime.UtcNow);
            OnPropertyChanged("Record");
            OnPropertyChanged("Id");
            OnPropertyChanged("Title");
            OnPropertyChanged("SavePath");
            OnPropertyChanged("InstallerPath");
            OnPropertyChanged("InstallerKind");
            OnPropertyChanged("IsFitGirl");
            OnPropertyChanged("ModernComponents");
            OnPropertyChanged("SilentSupported");
            OnPropertyChanged("Status");
            OnPropertyChanged("UsesEngine");
            OnPropertyChanged("IsAddedFolder");
            OnPropertyChanged("HasInstaller");
            OnPropertyChanged("IsQueued");
            OnPropertyChanged("IsRunning");
            OnPropertyChanged("IsBusy");
            OnPropertyChanged("IsInstalled");
            OnPropertyChanged("CanInstall");
            OnPropertyChanged("ShowInstallButton");
            OnPropertyChanged("CanPlay");
            OnPropertyChanged("ShowPlayButton");
            OnPropertyChanged("PlayButtonText");
            OnPropertyChanged("CanRemove");
            OnPropertyChanged("CanRunInstaller");
            OnPropertyChanged("ShowLegacyNotice");
            OnPropertyChanged("HasLog");
            OnPropertyChanged("LogPath");
            OnPropertyChanged("StatusText");
            OnPropertyChanged("StatusTone");
            OnPropertyChanged("InstallButtonText");
            OnPropertyChanged("InstallerKindText");
            OnPropertyChanged("MetaText");
            OnPropertyChanged("StatusDetail");
            OnPropertyChanged("ShowStatusDetail");
            OnPropertyChanged("PlanText");
            OnPropertyChanged("ShowPlan");
            OnPropertyChanged("LegacyNoticeText");
            OnPropertyChanged("ShowInstallProgress");
            OnPropertyChanged("InstallPhaseText");
            OnPropertyChanged("InstallActivityText");
            OnPropertyChanged("InstallBytesText");
            OnPropertyChanged("InstallSpeedText");
            OnPropertyChanged("ShowInstallSpeed");
            OnPropertyChanged("InstallEtaText");
            OnPropertyChanged("ShowInstallReassurance");
            OnPropertyChanged("InstallReassuranceText");
            OnPropertyChanged("InstallElapsedText");
            OnPropertyChanged("ShowInstallMetrics");
            OnPropertyChanged("InstallProgressValue");
            OnPropertyChanged("InstallProgressIndeterminate");
            OnPropertyChanged("InstallPercentText");
            OnPropertyChanged("ShowInstallPercent");
            OnPropertyChanged("IsCancelling");
            OnPropertyChanged("ShowCancelButton");
            OnPropertyChanged("CanCancel");
            OnPropertyChanged("CancelButtonText");
            OnPropertyChanged("InstallTargetText");
            OnPropertyChanged("ShowInstallTarget");
            OnPropertyChanged("Dependencies");
            OnPropertyChanged("ShowDependencies");
        }

        public static string FormatEta(int seconds)
        {
            if (seconds < 0)
            {
                seconds = 0;
            }

            var totalMinutes = seconds / 60;
            var secs = seconds % 60;
            if (totalMinutes >= 60)
            {
                var hours = totalMinutes / 60;
                var minutes = totalMinutes % 60;
                return string.Format(CultureInfo.InvariantCulture, "{0}h {1:00}m", hours, minutes);
            }

            return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", totalMinutes, secs);
        }

        private void SyncProgress(DateTime utcNow)
        {
            if (!IsBusy)
            {
                _progress.Update(null, null, null, utcNow);
                return;
            }

            _progress.Update(
                Record.InstallProgressPercent,
                Record.InstallPhase,
                Record.InstallEtaSeconds,
                utcNow);
        }

        private void RaiseProgressVisuals()
        {
            OnPropertyChanged("InstallProgressValue");
            OnPropertyChanged("InstallPercentText");
            OnPropertyChanged("InstallEtaText");
            OnPropertyChanged("ShowInstallReassurance");
            OnPropertyChanged("InstallReassuranceText");
        }
    }

    /// <summary>
    /// Presentation row for one detected runtime dependency.
    /// </summary>
    public sealed class RuntimeDependencyRow
    {
        public string Label { get; set; }
        public string StateText { get; set; }
        public string Detail { get; set; }
        public StatusTone Tone { get; set; }

        public bool HasDetail
        {
            get { return !string.IsNullOrWhiteSpace(Detail); }
        }

        public static RuntimeDependencyRow From(RuntimeDependencyStatus item)
        {
            var state = (item.State ?? string.Empty).Trim().ToLowerInvariant();
            string stateText;
            StatusTone tone;
            switch (state)
            {
                case RuntimeDependencyStates.Installed:
                    stateText = "Already on this PC";
                    tone = StatusTone.Good;
                    break;
                case RuntimeDependencyStates.Skipped:
                    stateText = "Skipped";
                    tone = StatusTone.Neutral;
                    break;
                case RuntimeDependencyStates.Pending:
                    stateText = "Queued";
                    tone = StatusTone.Info;
                    break;
                case RuntimeDependencyStates.Downloading:
                    stateText = item.ProgressPercent.HasValue
                        ? "Downloading " + item.ProgressPercent.Value.ToString("0", CultureInfo.InvariantCulture) + "%"
                        : "Downloading…";
                    tone = StatusTone.Info;
                    break;
                case RuntimeDependencyStates.Installing:
                    stateText = "Installing…";
                    tone = StatusTone.Info;
                    break;
                case RuntimeDependencyStates.Completed:
                    stateText = "Installed";
                    tone = StatusTone.Good;
                    break;
                case RuntimeDependencyStates.Failed:
                    stateText = "Failed";
                    tone = StatusTone.Danger;
                    break;
                case RuntimeDependencyStates.Cancelled:
                    stateText = "Cancelled";
                    tone = StatusTone.Warning;
                    break;
                default:
                    stateText = "Pending";
                    tone = StatusTone.Neutral;
                    break;
            }

            return new RuntimeDependencyRow
            {
                Label = string.IsNullOrWhiteSpace(item.Label) ? (item.Id ?? "Runtime") : item.Label,
                StateText = stateText,
                Detail = item.Message,
                Tone = tone
            };
        }
    }
}
