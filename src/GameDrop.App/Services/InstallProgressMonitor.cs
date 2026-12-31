using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace GameDrop.App.Services
{
    /// <summary>
    /// Best-effort, read-only progress sampler for a running silent Inno
    /// Setup installer. It tails the Inno Setup log and measures how much data
    /// has landed in the install folder, so the UI can show the current phase,
    /// what the installer is working on, bytes written and elapsed time.
    /// Inno Setup prints no percentage to its log, so the percentage and ETA
    /// are a smooth time-based estimate per phase: the bar always moves and is
    /// replaced by the exact value the engine reports on the FitGirl path.
    /// </summary>
    public sealed class InstallProgressMonitor
    {
        private const int LogChunkBytes = 64 * 1024;
        // The Inno fallback has no real byte counter, so folder scans are only
        // a light informational sample. Scanning every few seconds avoids
        // walking a 100k-file install tree while the installer is busy.
        private const int DefaultScanIntervalMs = 3000;
        private const int SlowScanIntervalMs = 6000;
        private const int SlowScanThresholdMs = 500;
        private const double StartingExpectedSeconds = 5d;
        private const double InstallingExpectedSecondsFitGirl = 150d;
        private const double InstallingExpectedSecondsInno = 90d;
        private const double ExtractingExpectedSeconds = 60d;
        private const double FinalizingExpectedSeconds = 15d;

        private readonly string _installerLogPath;
        private readonly string _installPath;
        private readonly bool _isFitGirl;
        private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
        private readonly char[] _charBuffer = new char[Encoding.UTF8.GetMaxCharCount(LogChunkBytes)];
        private readonly byte[] _byteBuffer = new byte[LogChunkBytes];

        private DateTimeOffset _startedAt;
        private DateTimeOffset _startedAtUtc;
        private long _logOffset;
        private string _partialLine = string.Empty;
        private bool _innoStarted;
        private bool _innoSucceeded;
        private bool _innoFailed;
        private string _pendingDest;
        private string _currentDest;

        private DateTime _lastScanUtc = DateTime.MinValue;
        private int _scanIntervalMs = DefaultScanIntervalMs;
        private string _liveRecentFile;

        private string _lastProgressPhase;
        private DateTime _progressPhaseStartedUtc;
        private double _progressPhaseStart;
        private double _progressPhaseCap;
        private double _progressPhaseExpectedSeconds;
        private double _maxPercent;

        public InstallProgressMonitor(string installerLogPath, string installPath, bool isFitGirl)
        {
            _installerLogPath = string.IsNullOrWhiteSpace(installerLogPath) ? null : installerLogPath.Trim();
            _installPath = string.IsNullOrWhiteSpace(installPath) ? null : installPath.Trim();
            _isFitGirl = isFitGirl;
            Phase = InstallPhases.Starting;
            Message = "Starting the installer…";
            Activity = "Waiting for the installer to initialize…";
        }

        public string Phase { get; private set; }
        public string Message { get; private set; }
        public string Activity { get; private set; }
        public double? ProgressPercent { get; private set; }
        public long BytesWritten { get; private set; }
        public long? TotalBytes { get { return null; } }
        public double? SpeedBytesPerSecond { get { return null; } }
        public int? EtaSeconds { get; private set; }
        public int FilesInstalled { get; private set; }
        public int ElapsedSeconds { get; private set; }

        public void Start(DateTimeOffset startedAt)
        {
            _startedAt = startedAt == default(DateTimeOffset) ? DateTimeOffset.Now : startedAt;
            _startedAtUtc = _startedAt.ToUniversalTime();
            Sample();
        }

        /// <summary>
        /// Reads new installer log lines, refreshes the install folder size on
        /// its adaptive schedule, and recomputes the phase and activity text.
        /// </summary>
        public void Sample()
        {
            TailInstallerLog();
            ScanInstallFolderIfDue();
            ComputeState();
        }

        private void TailInstallerLog()
        {
            if (_installerLogPath == null)
            {
                return;
            }

            try
            {
                if (!File.Exists(_installerLogPath))
                {
                    return;
                }

                using (var stream = new FileStream(
                    _installerLogPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length < _logOffset)
                    {
                        _logOffset = 0;
                        _partialLine = string.Empty;
                        _decoder.Reset();
                    }

                    if (stream.Length == _logOffset)
                    {
                        return;
                    }

                    stream.Seek(_logOffset, SeekOrigin.Begin);
                    int read;
                    while ((read = stream.Read(_byteBuffer, 0, _byteBuffer.Length)) > 0)
                    {
                        _logOffset += read;
                        var chars = _decoder.GetChars(_byteBuffer, 0, read, _charBuffer, 0, false);
                        if (chars > 0)
                        {
                            _partialLine += new string(_charBuffer, 0, chars);
                            ProcessBufferedLines();
                        }
                    }
                }
            }
            catch (IOException)
            {
                // The installer may be rotating or flushing the log; retry next sample.
            }
            catch (UnauthorizedAccessException)
            {
                // Retry next sample.
            }
            catch (Exception)
            {
                // Progress sampling must never disturb the installation.
            }
        }

        private void ProcessBufferedLines()
        {
            while (true)
            {
                var newline = _partialLine.IndexOf('\n');
                if (newline < 0)
                {
                    break;
                }

                var line = _partialLine.Substring(0, newline).TrimEnd('\r');
                _partialLine = _partialLine.Substring(newline + 1);
                ProcessLine(line);
            }

            if (_partialLine.Length > 8192)
            {
                _partialLine = _partialLine.Substring(_partialLine.Length - 4096);
            }
        }

        private void ProcessLine(string raw)
        {
            var line = (raw ?? string.Empty).Trim();
            if (line.Length == 0)
            {
                return;
            }

            if (line.IndexOf("Starting the installation process.", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                _innoStarted = true;
                _innoSucceeded = false;
                _innoFailed = false;
                return;
            }

            const string destMarker = "Dest filename:";
            var destIndex = line.IndexOf(destMarker, StringComparison.OrdinalIgnoreCase);
            if (destIndex >= 0)
            {
                var value = line.Substring(destIndex + destMarker.Length).Trim().Trim('"');
                if (value.Length > 0)
                {
                    _pendingDest = value;
                }

                return;
            }

            if (line.IndexOf("Installing the file.", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                _innoStarted = true;
                _currentDest = _pendingDest;
                return;
            }

            if (line.IndexOf("Successfully installed the file.", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                FilesInstalled++;
                _currentDest = null;
                _pendingDest = null;
                return;
            }

            if (line.IndexOf("Installation process succeeded.", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                _innoSucceeded = true;
                _currentDest = null;
                return;
            }

            if (line.IndexOf("Installation process failed", StringComparison.OrdinalIgnoreCase) >= 0
                || line.IndexOf("Message box (OK):", StringComparison.OrdinalIgnoreCase) >= 0
                || line.IndexOf(" -- Error", StringComparison.OrdinalIgnoreCase) >= 0
                || line.IndexOf("Error:", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                _innoFailed = true;
            }
        }

        private void ScanInstallFolderIfDue()
        {
            if (_installPath == null)
            {
                return;
            }

            var now = DateTime.UtcNow;
            if (_lastScanUtc != DateTime.MinValue
                && (now - _lastScanUtc).TotalMilliseconds < _scanIntervalMs)
            {
                return;
            }

            _lastScanUtc = now;
            var watch = Stopwatch.StartNew();
            long bytes = 0;
            string mostRecentPath = null;
            var mostRecentUtc = DateTime.MinValue;
            MeasureDirectory(_installPath, 0, ref bytes, ref mostRecentPath, ref mostRecentUtc);
            watch.Stop();

            _scanIntervalMs = watch.ElapsedMilliseconds > SlowScanThresholdMs
                ? SlowScanIntervalMs
                : DefaultScanIntervalMs;

            BytesWritten = bytes;
            _liveRecentFile = mostRecentPath != null
                && mostRecentUtc >= _startedAtUtc.UtcDateTime.AddSeconds(-5)
                ? mostRecentPath
                : null;
        }

        private void ComputeState()
        {
            var now = DateTimeOffset.Now;
            var elapsed = (now - _startedAt).TotalSeconds;
            ElapsedSeconds = elapsed <= 0 ? 0 : (int)Math.Min(int.MaxValue, elapsed);
            var nowUtc = now.UtcDateTime;

            if (_innoFailed)
            {
                Phase = InstallPhases.Installing;
                EtaSeconds = null;
                Message = "The installer reported a problem. See the install log for details.";
                Activity = _currentDest != null
                    ? "Stopped at " + RelativeDisplay(_currentDest)
                    : "Waiting for the installer to exit…";
                return;
            }

            if (_innoSucceeded)
            {
                if (_isFitGirl)
                {
                    Phase = InstallPhases.Extracting;
                    Message = "Extracting game data (FitGirl repack)…";
                    var recent = RelativeDisplay(_liveRecentFile);
                    Activity = recent != null
                        ? "Writing " + recent
                        : "Unpacking game files into the install folder…";
                    ApplyEstimatedProgress("extracting", 90d, 99d, ExtractingExpectedSeconds, nowUtc);
                }
                else
                {
                    Phase = InstallPhases.Finalizing;
                    Message = "Finishing the installation…";
                    var recent = RelativeDisplay(_liveRecentFile);
                    Activity = recent != null
                        ? "Finishing " + recent
                        : "Waiting for the installer to finish…";
                    ApplyEstimatedProgress("finalizing", 90d, 99.6d, FinalizingExpectedSeconds, nowUtc);
                }

                return;
            }

            if (_innoStarted)
            {
                Phase = InstallPhases.Installing;
                Message = "Installing files…";
                if (_currentDest != null)
                {
                    Activity = "Installing " + RelativeDisplay(_currentDest);
                }
                else
                {
                    var recent = RelativeDisplay(_liveRecentFile);
                    Activity = recent != null ? "Writing " + recent : "Preparing files…";
                }

                ApplyEstimatedProgress(
                    "installing",
                    2.5d,
                    90d,
                    _isFitGirl ? InstallingExpectedSecondsFitGirl : InstallingExpectedSecondsInno,
                    nowUtc);
                return;
            }

            Phase = InstallPhases.Starting;
            Message = "Starting the installer…";
            var initial = RelativeDisplay(_liveRecentFile);
            Activity = initial != null ? "Writing " + initial : "Waiting for the installer to initialize…";
            ApplyEstimatedProgress("starting", 0d, 2.5d, StartingExpectedSeconds, nowUtc);
        }

        /// <summary>
        /// Time-based progress for the Inno path. Each phase eases from its
        /// start value toward a cap it never reaches, so the bar keeps moving
        /// while the installer runs and leaves room for the next phase. The
        /// reported percentage is monotonic and never exceeds the phase cap.
        /// </summary>
        private void ApplyEstimatedProgress(
            string phaseKey,
            double startPercent,
            double capPercent,
            double expectedSeconds,
            DateTime nowUtc)
        {
            if (!string.Equals(_lastProgressPhase, phaseKey, StringComparison.Ordinal))
            {
                _lastProgressPhase = phaseKey;
                _progressPhaseStartedUtc = nowUtc;
                _progressPhaseStart = Math.Max(startPercent, _maxPercent);
                if (_progressPhaseStart > capPercent)
                {
                    _progressPhaseStart = capPercent;
                }

                _progressPhaseCap = capPercent;
                _progressPhaseExpectedSeconds = expectedSeconds <= 0d ? 1d : expectedSeconds;
            }

            var t = (nowUtc - _progressPhaseStartedUtc).TotalSeconds;
            if (t < 0d)
            {
                t = 0d;
            }

            var horizon = _progressPhaseExpectedSeconds / 2.5d;
            var progress = _progressPhaseStart
                + ((_progressPhaseCap - _progressPhaseStart) * (1d - Math.Exp(-t / horizon)));
            if (progress > _maxPercent)
            {
                _maxPercent = progress;
            }

            ProgressPercent = Math.Max(0d, Math.Min(100d, _maxPercent));
            var remaining = _progressPhaseExpectedSeconds - t;
            EtaSeconds = remaining > 0d ? (int?)Math.Ceiling(remaining) : null;
        }

        private string RelativeDisplay(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return null;
            }

            try
            {
                if (_installPath != null)
                {
                    var root = Path.GetFullPath(_installPath)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    var full = Path.GetFullPath(fullPath);
                    if (full.Length > root.Length + 1
                        && full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        return full.Substring(root.Length + 1);
                    }
                }

                return Path.GetFileName(fullPath);
            }
            catch (Exception)
            {
                return fullPath;
            }
        }

        private static void MeasureDirectory(
            string directory,
            int depth,
            ref long bytes,
            ref string mostRecentPath,
            ref DateTime mostRecentUtc)
        {
            if (depth > 32)
            {
                return;
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        if (!info.Exists)
                        {
                            continue;
                        }

                        bytes += info.Length;
                        var written = info.LastWriteTimeUtc;
                        if (written > mostRecentUtc)
                        {
                            mostRecentUtc = written;
                            mostRecentPath = file;
                        }
                    }
                    catch (Exception)
                    {
                        // Files can be locked or removed while the installer works.
                    }
                }
            }
            catch (Exception)
            {
                // Directory may be unreadable for a moment; keep partial totals.
            }

            List<string> children = null;
            try
            {
                foreach (var child in Directory.EnumerateDirectories(directory))
                {
                    if (children == null)
                    {
                        children = new List<string>();
                    }

                    children.Add(child);
                }
            }
            catch (Exception)
            {
                // Keep whatever children were collected.
            }

            if (children == null)
            {
                return;
            }

            foreach (var child in children)
            {
                try
                {
                    var attributes = File.GetAttributes(child);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }
                }
                catch (Exception)
                {
                    continue;
                }

                MeasureDirectory(child, depth + 1, ref bytes, ref mostRecentPath, ref mostRecentUtc);
            }
        }
    }
}
