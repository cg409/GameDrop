using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace GameDrop.App.Services
{
    /// <summary>
    /// Helpers and command-line construction for the bundled FitGirl install
    /// engine (arc-unpack by JoeyKhd, MIT / Apache-2.0). The engine installs
    /// FitGirl repacks with the repack's own steps on a parallel unpacker and
    /// draws live progress bars when its stderr is a real console.
    /// </summary>
    public static class InstallEngine
    {
        public const string EnginePathEnvironmentVariable = "GAMEDROP_ENGINE_PATH";
        public const string EngineExecutableName = "arc-unpack.exe";
        public const string EngineFolderName = "engine";

        /// <summary>
        /// The engine bundled next to GameDrop, or the override supplied with
        /// GAMEDROP_ENGINE_PATH. The override is returned verbatim even when
        /// the file is missing so callers (and tests) can force the fallback.
        /// </summary>
        public static string ResolveEnginePath()
        {
            try
            {
                var overridePath = Environment.GetEnvironmentVariable(EnginePathEnvironmentVariable);
                if (!string.IsNullOrWhiteSpace(overridePath))
                {
                    return overridePath.Trim();
                }
            }
            catch (Exception)
            {
                // Fall through to the bundled location.
            }

            return Path.Combine(DefaultEngineDirectory(), EngineExecutableName);
        }

        public static bool IsAvailable
        {
            get { return File.Exists(ResolveEnginePath()); }
        }

        /// <summary>
        /// Picks the engine executable for the elevated helper. A path sent
        /// with the request is honored verbatim even when the file is
        /// missing: the app has already decided to fall back to the silent
        /// Inno Setup installer in that case, and the helper must not pick up
        /// a different engine (for example an override that disabled it).
        /// Without a request path it uses the environment override or the
        /// engine next to the helper.
        /// </summary>
        public static string ResolveHelperEnginePath(InstallHelperRequest request)
        {
            if (request != null && !string.IsNullOrWhiteSpace(request.EnginePath))
            {
                return request.EnginePath.Trim();
            }

            var local = ResolveEnginePath();
            if (File.Exists(local))
            {
                return local;
            }

            var besideHelper = Path.Combine(DefaultEngineDirectory(), EngineExecutableName);
            return File.Exists(besideHelper) ? besideHelper : local;
        }

        private static string DefaultEngineDirectory()
        {
            var baseDirectory = AppDomain.CurrentDomain.BaseDirectory ?? string.Empty;
            return Path.Combine(baseDirectory, EngineFolderName);
        }

        /// <summary>
        /// Cache folder handed to the engine. Uses the path sent with the
        /// request, otherwise &lt;data root&gt;\engine-cache derived from the
        /// status path (&lt;root&gt;\installs\&lt;job&gt;.status.json).
        /// </summary>
        public static string ResolveEngineCachePath(InstallHelperRequest request)
        {
            if (request != null && !string.IsNullOrWhiteSpace(request.EngineCachePath))
            {
                return request.EngineCachePath.Trim();
            }

            if (request != null && !string.IsNullOrWhiteSpace(request.StatusPath))
            {
                try
                {
                    var statusFull = Path.GetFullPath(request.StatusPath.Trim());
                    var installsDirectory = Path.GetDirectoryName(statusFull);
                    if (!string.IsNullOrEmpty(installsDirectory))
                    {
                        var trimmedInstalls = installsDirectory.TrimEnd(
                            Path.DirectorySeparatorChar,
                            Path.AltDirectorySeparatorChar);
                        var root = Path.GetDirectoryName(trimmedInstalls);
                        if (!string.IsNullOrEmpty(root))
                        {
                            return Path.Combine(root, "engine-cache");
                        }
                    }
                }
                catch (Exception)
                {
                    // Fall through to a temporary cache folder.
                }
            }

            return Path.Combine(Path.GetTempPath(), "GameDrop", "engine-cache");
        }

        /// <summary>
        /// Engine command line for a FitGirl repack:
        /// install &lt;repack&gt; &lt;target&gt; --no-elevate --cache-dir &lt;cache&gt;
        /// --shortcuts [--runtimes]. The helper process already runs elevated,
        /// so the engine itself is told not to elevate again.
        /// </summary>
        public static string BuildInstallArguments(InstallHelperRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var installerPath = (request.InstallerPath ?? string.Empty).Trim();
            string repackFolder;
            try
            {
                repackFolder = Path.GetDirectoryName(Path.GetFullPath(installerPath));
            }
            catch (Exception)
            {
                repackFolder = null;
            }

            if (string.IsNullOrWhiteSpace(repackFolder))
            {
                repackFolder = (request.DownloadFolder ?? string.Empty).Trim();
            }

            var target = (request.InstallPath ?? string.Empty).Trim().TrimEnd('\\');
            var cache = ResolveEngineCachePath(request);
            var runtimes = request.AllowVisualCpp && request.AllowDirectX && !request.DependenciesHandled;
            return BuildEngineCommandLine(repackFolder, target, cache, true, runtimes, request.LimitMemoryTo2Gb);
        }

        public static string BuildEngineCommandLine(
            string repackFolder,
            string targetFolder,
            string cacheFolder,
            bool shortcuts,
            bool runtimes,
            bool limitMemoryTo2Gb = false)
        {
            var arguments = new List<string>(10);
            arguments.Add("install");
            arguments.Add(repackFolder ?? string.Empty);
            arguments.Add(targetFolder ?? string.Empty);
            arguments.Add("--no-elevate");
            arguments.Add("--cache-dir");
            arguments.Add(cacheFolder ?? string.Empty);
            if (shortcuts)
            {
                arguments.Add("--shortcuts");
            }

            if (runtimes)
            {
                arguments.Add("--runtimes");
            }

            if (limitMemoryTo2Gb)
            {
                // Opt-in retry after a failed/crashed install: keep the engine
                // to roughly 2 GB of RAM. Normal installs stay unthrottled.
                arguments.Add("--memory-limit");
                arguments.Add("2");
            }

            return EngineHelpers.JoinQuoted(arguments);
        }

        /// <summary>
        /// Forcefully stops a process and its children (same approach the
        /// reference installer uses).
        /// </summary>
        public static void TaskKillTree(int pid, int waitMs)
        {
            EngineHelpers.TaskKillTree(pid, waitMs);
        }
    }

    internal static class EngineHelpers
    {
        public static string QuoteArg(string arg)
        {
            if (arg == null) arg = "";
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return arg;
            var sb = new StringBuilder();
            sb.Append('"');
            var backslashes = 0;
            foreach (var c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    sb.Append('\\', backslashes);
                    sb.Append(c);
                    backslashes = 0;
                }
            }

            sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        public static string JoinQuoted(IEnumerable<string> args)
        {
            var sb = new StringBuilder();
            var first = true;
            foreach (var arg in args)
            {
                if (!first) sb.Append(' ');
                first = false;
                sb.Append(QuoteArg(arg));
            }

            return sb.ToString();
        }

        public static void TaskKillTree(int pid, int waitMs)
        {
            try
            {
                var psi = new ProcessStartInfo(
                    "taskkill.exe",
                    "/PID " + pid.ToString(CultureInfo.InvariantCulture) + " /T /F");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (var killer = Process.Start(psi))
                {
                    if (killer != null) killer.WaitForExit(waitMs);
                }
            }
            catch (Exception)
            {
                // Best effort only.
            }
        }

        public static string Shorten(string s, int max)
        {
            if (s == null) return "";
            s = s.Replace("\r", " ").Replace("\n", " ");
            if (s.Length <= max) return s;
            if (max <= 3) return s.Substring(0, max);
            return s.Substring(0, max - 3) + "...";
        }
    }

    internal static class LineCleaner
    {
        private static readonly Regex AnsiRegex = new Regex(
            @"\x1B\[[0-9;?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)|\x1B[@-Z\\-_]",
            RegexOptions.Compiled);

        public static string StripAnsi(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            return AnsiRegex.Replace(s, "");
        }

        /// <summary>Strips ANSI codes and in-place progress (\r) noise; returns null for blank lines.</summary>
        public static string Clean(string raw)
        {
            if (raw == null) return null;
            var s = StripAnsi(raw);
            if (s.IndexOf('\r') >= 0)
            {
                var parts = s.Split('\r');
                string last = null;
                for (var i = parts.Length - 1; i >= 0; i--)
                {
                    if (parts[i].Trim().Length > 0)
                    {
                        last = parts[i];
                        break;
                    }
                }

                if (last == null) return null;
                s = last;
            }

            s = s.TrimEnd();
            if (s.Length == 0) return null;
            return s;
        }

        /// <summary>Formats seconds the way the engine status line does ("1m 5s").</summary>
        public static string FormatDuration(double seconds)
        {
            if (seconds < 0) seconds = 0;
            var total = (long)Math.Round(seconds);
            var h = total / 3600;
            var m = (total % 3600) / 60;
            var s = total % 60;
            if (h > 0) return string.Format(CultureInfo.InvariantCulture, "{0}h {1}m {2}s", h, m, s);
            if (m > 0) return string.Format(CultureInfo.InvariantCulture, "{0}m {1}s", m, s);
            return string.Format(CultureInfo.InvariantCulture, "{0}s", s);
        }
    }

    internal sealed class EngineBar
    {
        public string Prefix = "";
        public long Done;
        public long Total;
        public string Method = "";
        public bool IsTotal;
        public bool IsMd5;
        public string Raw = "";
    }

    internal sealed class LogicalRow
    {
        public string Text = "";
        public List<string> PhysicalRows = new List<string>();
    }

    internal sealed class ScreenFrame
    {
        public int Width;
        public int Height;
        public List<string> LogPhysicalRows = new List<string>();
        public List<EngineBar> Bars = new List<EngineBar>();
    }

    internal static class EngineScreenParser
    {
        private static readonly Regex BarRegex = new Regex(
            @"^(?<prefix>.+?)\s+\[[=> ]{40}\]\s+(?<done>\d+(?:\.\d+)?)\s*(?<dunit>[A-Za-z]+)\s*/\s*(?<total>\d+(?:\.\d+)?)\s*(?<tunit>[A-Za-z]+)(?:\s+(?<rest>.*))?$",
            RegexOptions.Compiled);
        private static readonly Regex RateRegex = new Regex(
            @"^(?<rate>\S+\s+\S+/s)\s+(?<method>.+)$",
            RegexOptions.Compiled);

        public static ScreenFrame Parse(IList<string> rawRows, int width, int height)
        {
            var frame = new ScreenFrame();
            frame.Width = width;
            frame.Height = height;
            var logical = new List<LogicalRow>();
            LogicalRow current = null;
            for (var y = 0; y < rawRows.Count; y++)
            {
                var raw = rawRows[y] ?? "";
                if (raw.Length > width) raw = raw.Substring(0, width);
                var row = raw.TrimEnd();
                if (current == null)
                {
                    if (row.Length == 0) continue;
                    current = new LogicalRow();
                }

                current.PhysicalRows.Add(row);
                if (row.Length > 0) current.Text += row;
                var full = row.Length >= width;
                if (!full)
                {
                    logical.Add(current);
                    current = null;
                }
            }

            if (current != null) logical.Add(current);

            var barStart = logical.Count;
            while (barStart > 0)
            {
                EngineBar bar;
                if (!TryParseBar(logical[barStart - 1].Text, out bar)) break;
                barStart--;
            }

            for (var i = 0; i < barStart; i++)
            {
                frame.LogPhysicalRows.AddRange(logical[i].PhysicalRows);
            }

            for (var i = barStart; i < logical.Count; i++)
            {
                EngineBar bar;
                if (TryParseBar(logical[i].Text, out bar)) frame.Bars.Add(bar);
            }

            return frame;
        }

        public static bool TryParseBar(string line, out EngineBar bar)
        {
            bar = null;
            if (string.IsNullOrEmpty(line)) return false;
            var text = line.TrimEnd();
            var m = BarRegex.Match(text);
            if (!m.Success) return false;
            long done, total;
            if (!TryParseSize(m.Groups["done"].Value, m.Groups["dunit"].Value, out done)) return false;
            if (!TryParseSize(m.Groups["total"].Value, m.Groups["tunit"].Value, out total)) return false;
            var prefix = m.Groups["prefix"].Value.Trim();
            if (prefix.Length == 0) return false;
            var rest = m.Groups["rest"].Value.Trim();
            var b = new EngineBar();
            b.Prefix = prefix;
            b.Done = done;
            b.Total = total;
            b.Raw = text;
            b.IsTotal = prefix.Equals("total", StringComparison.OrdinalIgnoreCase);
            if (b.IsTotal)
            {
                b.Method = "";
            }
            else
            {
                var rm = RateRegex.Match(rest);
                b.Method = rm.Success ? rm.Groups["method"].Value.Trim() : rest;
                b.IsMd5 = b.Method.Equals("md5", StringComparison.OrdinalIgnoreCase)
                    || b.Method.StartsWith("md5 ", StringComparison.OrdinalIgnoreCase)
                    || prefix.StartsWith("checking ", StringComparison.OrdinalIgnoreCase);
            }

            bar = b;
            return true;
        }

        private static bool TryParseSize(string number, string unit, out long bytes)
        {
            bytes = 0;
            double value;
            if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return false;
            if (value < 0) return false;
            var u = (unit ?? "").Trim();
            if (u.Length == 0) return false;
            var exp = 0;
            var binary = false;
            if (!u.Equals("B", StringComparison.OrdinalIgnoreCase))
            {
                var c = char.ToUpperInvariant(u[0]);
                var idx = "KMGTPE".IndexOf(c);
                if (idx < 0) return false;
                exp = idx + 1;
                binary = u.Length >= 2 && (u[1] == 'i' || u[1] == 'I');
            }

            var mult = Math.Pow(binary ? 1024.0 : 1000.0, exp);
            var v = value * mult;
            if (v >= (double)long.MaxValue) return false;
            bytes = (long)Math.Round(v);
            return true;
        }
    }

    /// <summary>Diffs physical screen rows between snapshots and joins wrapped rows into log lines.</summary>
    internal sealed class ScreenLogScraper
    {
        private List<string> _previousRows = new List<string>();
        private readonly StringBuilder _pending = new StringBuilder();
        private bool _pendingActive;
        private int _previousWidth;

        public void Process(ScreenFrame frame, List<string> newLines)
        {
            var current = frame.LogPhysicalRows;
            var overlap = LargestOverlap(_previousRows, current);
            if (frame.Width != _previousWidth)
            {
                if (_previousWidth != 0) overlap = 0;
                _previousWidth = frame.Width;
            }

            for (var i = overlap; i < current.Count; i++)
            {
                Feed(current[i], frame.Width, newLines);
            }

            _previousRows = current;
        }

        public void Flush(List<string> newLines)
        {
            if (_pendingActive)
            {
                var line = _pending.ToString().TrimEnd();
                _pending.Length = 0;
                _pendingActive = false;
                if (line.Length > 0) newLines.Add(line);
            }
        }

        private void Feed(string row, int width, List<string> newLines)
        {
            if (_pendingActive)
            {
                if (row.Length == 0)
                {
                    Emit(newLines);
                    return;
                }

                _pending.Append(row);
                if (row.Length < width) Emit(newLines);
            }
            else
            {
                if (row.Length == 0) return;
                _pending.Length = 0;
                _pending.Append(row);
                _pendingActive = true;
                if (row.Length < width) Emit(newLines);
            }
        }

        private void Emit(List<string> newLines)
        {
            var line = _pending.ToString().TrimEnd();
            _pending.Length = 0;
            _pendingActive = false;
            if (line.Length > 0) newLines.Add(line);
        }

        private static int LargestOverlap(IList<string> prev, IList<string> cur)
        {
            var max = Math.Min(prev.Count, cur.Count);
            for (var k = max; k >= 1; k--)
            {
                var ok = true;
                var p0 = prev.Count - k;
                for (var i = 0; i < k; i++)
                {
                    if (!string.Equals(prev[p0 + i], cur[i], StringComparison.Ordinal))
                    {
                        ok = false;
                        break;
                    }
                }

                if (ok) return k;
            }

            return 0;
        }
    }

    internal sealed class InstallProgress
    {
        public bool HasProgress;
        public long TotalBytes;
        public long ExtractionDone;
        public double Percent;
        public int BarValue;
        public double SpeedBytesPerSec;
        public long RemainingBytes;
        public string JobLabel = "";
        public bool NoActiveJob;
    }

    /// <summary>
    /// Turns engine bar snapshots into an extraction-based overall progress. The engine's
    /// total bar adds verification bytes and extraction bytes together. Extraction progress
    /// is therefore tracked directly from the extraction job bars ("fg-01.bin #1", ...) and
    /// crossed with a verification-safe lower bound of the total bar
    /// (totalDone - totalLen, which can never exceed real extraction progress). Once archive
    /// verification finishes, that lower bound is exact even when the short-lived "checking
    /// ..." bars were never visible in a screen capture; while verification is still running
    /// the extraction job bars carry the progress instead of relying on catching verify bars.
    /// </summary>
    internal sealed class InstallProgressTracker
    {
        private sealed class ExtractJob
        {
            public long Done;
            public long Total;
            public int AbsentFrames;
            public bool Seen;
        }

        private sealed class FinishedJob
        {
            public long Total;
            public int Frame;
        }

        private struct Sample
        {
            public double Time;
            public long Bytes;
        }

        private const double SpeedWindowSeconds = 8.0;
        private const double SpeedHoldSeconds = 20.0;
        // A bar can be missing from a single capture because the console was redrawn
        // mid-poll. Only after this many consecutive captures without it is the job
        // counted as finished at its full size.
        private const int AbsentFramesToFinish = 5;
        // How long a finished prefix may reappear after a capture gap and still be the
        // same job (a flicker) instead of a new job that happens to reuse the label.
        private const int ReappearWindowFrames = 80;

        private readonly Dictionary<string, ExtractJob> _extractJobs =
            new Dictionary<string, ExtractJob>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, FinishedJob> _finishedJobs =
            new Dictionary<string, FinishedJob>(StringComparer.OrdinalIgnoreCase);
        private readonly List<Sample> _samples = new List<Sample>();
        private readonly List<EngineBar> _activeBars = new List<EngineBar>();
        private int _frame;
        private long _finishedExtractionBytes;
        private bool _haveTotal;
        private long _totalDone;
        private long _totalLen;
        private long _extractionDone;
        private double _lastValidSpeed;
        private double _lastGrowthSeconds;
        private InstallProgress _last = new InstallProgress();

        public void Reset()
        {
            _extractJobs.Clear();
            _finishedJobs.Clear();
            _samples.Clear();
            _activeBars.Clear();
            _frame = 0;
            _finishedExtractionBytes = 0;
            _haveTotal = false;
            _totalDone = 0;
            _totalLen = 0;
            _extractionDone = 0;
            _lastValidSpeed = 0d;
            _lastGrowthSeconds = 0d;
            _last = new InstallProgress();
        }

        public InstallProgress Last
        {
            get { return _last; }
        }

        public InstallProgress Update(IList<EngineBar> bars, double nowSeconds)
        {
            if (bars != null)
            {
                _frame++;
                _activeBars.Clear();
                for (var i = 0; i < bars.Count; i++)
                {
                    var bar = bars[i];
                    if (bar == null) continue;
                    _activeBars.Add(bar);
                    if (bar.IsTotal && bar.Total > 0)
                    {
                        _haveTotal = true;
                        _totalDone = bar.Done;
                        _totalLen = bar.Total;
                    }
                }

                // Extraction jobs: every bar that is neither the overall total nor an
                // md5 verification bar. Progress is accumulated per job label so a
                // finished job keeps counting after its bar leaves the console.
                for (var i = 0; i < _activeBars.Count; i++)
                {
                    var bar = _activeBars[i];
                    if (bar.IsTotal || bar.IsMd5 || bar.Total <= 0) continue;
                    var key = bar.Prefix ?? string.Empty;
                    if (key.Length == 0) continue;
                    ExtractJob job;
                    if (!_extractJobs.TryGetValue(key, out job))
                    {
                        FinishedJob finished;
                        if (_finishedJobs.TryGetValue(key, out finished)
                            && finished.Total == bar.Total
                            && _frame - finished.Frame <= ReappearWindowFrames)
                        {
                            // The same job flickering back after a capture gap: undo
                            // the finalization (it was counted at Total) so it is not
                            // counted twice.
                            _finishedExtractionBytes -= finished.Total;
                            if (_finishedExtractionBytes < 0) _finishedExtractionBytes = 0;
                            _finishedJobs.Remove(key);
                            job = new ExtractJob { Done = finished.Total, Total = finished.Total };
                        }
                        else
                        {
                            job = new ExtractJob();
                        }

                        _extractJobs[key] = job;
                    }

                    job.Seen = true;
                    job.AbsentFrames = 0;
                    if (bar.Total > job.Total) job.Total = bar.Total;
                    if (bar.Done > job.Done) job.Done = bar.Done;
                    if (job.Done > job.Total) job.Done = job.Total;
                }

                List<string> vanished = null;
                foreach (var kv in _extractJobs)
                {
                    var job = kv.Value;
                    if (job.Seen)
                    {
                        job.Seen = false;
                        continue;
                    }

                    job.AbsentFrames++;
                    if (job.AbsentFrames >= AbsentFramesToFinish)
                    {
                        if (vanished == null) vanished = new List<string>();
                        vanished.Add(kv.Key);
                    }
                }

                if (vanished != null)
                {
                    for (var i = 0; i < vanished.Count; i++)
                    {
                        var key = vanished[i];
                        var job = _extractJobs[key];
                        _extractJobs.Remove(key);
                        var total = Math.Max(job.Total, job.Done);
                        _finishedExtractionBytes += total;
                        _finishedJobs[key] = new FinishedJob { Total = total, Frame = _frame };
                    }

                    // Keep the remembered finished labels bounded.
                    if (_finishedJobs.Count > 256)
                    {
                        List<string> stale = null;
                        foreach (var kv in _finishedJobs)
                        {
                            if (_frame - kv.Value.Frame > ReappearWindowFrames)
                            {
                                if (stale == null) stale = new List<string>();
                                stale.Add(kv.Key);
                            }
                        }

                        if (stale != null)
                        {
                            for (var i = 0; i < stale.Count; i++) _finishedJobs.Remove(stale[i]);
                        }
                    }
                }
            }

            if (!_haveTotal || _totalLen <= 0)
            {
                // Keep the last good values and speed across a temporary gap
                // in the engine bars instead of flashing back to zero.
                if (_last != null && _last.HasProgress)
                {
                    AddSample(nowSeconds, _extractionDone);
                    _last.SpeedBytesPerSec = ComputeSpeed(nowSeconds);
                    return _last;
                }

                return _last ?? new InstallProgress();
            }

            long tracked = _finishedExtractionBytes;
            foreach (var kv in _extractJobs)
            {
                var job = kv.Value;
                tracked += job.Total > 0 ? Math.Min(job.Done, job.Total) : job.Done;
            }

            // Verification bytes reported through the total bar can never be more than
            // the overall length (the packed archive size), so anything the total bar
            // shows beyond that length is extraction that has already finished. This is
            // exact once archive verification is done and never overstates extraction.
            var lowerBound = _totalDone - _totalLen;
            if (lowerBound < 0) lowerBound = 0;

            var estimate = Math.Max(lowerBound, tracked);
            if (estimate > _totalLen) estimate = _totalLen;
            if (estimate < _extractionDone) estimate = _extractionDone;
            _extractionDone = estimate;

            AddSample(nowSeconds, _extractionDone);
            var speed = ComputeSpeed(nowSeconds);

            var p = new InstallProgress();
            p.HasProgress = true;
            p.TotalBytes = _totalLen;
            p.ExtractionDone = _extractionDone;
            p.RemainingBytes = Math.Max(0, _totalLen - _extractionDone);
            p.SpeedBytesPerSec = speed;
            FillRatio(p, _extractionDone, _totalLen);

            EngineBar bestExtract = null;
            EngineBar bestVerify = null;
            for (var i = 0; i < _activeBars.Count; i++)
            {
                var bar = _activeBars[i];
                if (bar.IsTotal) continue;
                if (bar.IsMd5)
                {
                    if (bestVerify == null || bar.Total > bestVerify.Total) bestVerify = bar;
                }
                else
                {
                    if (bestExtract == null || bar.Total > bestExtract.Total) bestExtract = bar;
                }
            }

            if (bestExtract != null) p.JobLabel = bestExtract.Prefix;
            else if (bestVerify != null) p.JobLabel = bestVerify.Prefix;
            else
            {
                p.NoActiveJob = true;
                p.JobLabel = "";
            }

            _last = p;
            return p;
        }

        /// <summary>
        /// Called when the engine reports that extraction is over (the phase moved on
        /// to the final file check, runtimes or Done). Every job still being tracked
        /// belonged to a completed extraction, so it counts at full size. This also
        /// covers runs without archive verification, where the total bar is pure
        /// extraction and the final jobs leave the console with the phase change.
        /// </summary>
        public InstallProgress CompleteExtraction()
        {
            if (!_haveTotal || _totalLen <= 0)
            {
                return _last;
            }

            List<string> keys = null;
            foreach (var kv in _extractJobs)
            {
                if (keys == null) keys = new List<string>();
                keys.Add(kv.Key);
            }

            if (keys != null)
            {
                for (var i = 0; i < keys.Count; i++)
                {
                    var key = keys[i];
                    var job = _extractJobs[key];
                    _extractJobs.Remove(key);
                    _finishedExtractionBytes += Math.Max(job.Total, job.Done);
                }
            }

            var lowerBound = _totalDone - _totalLen;
            if (lowerBound < 0) lowerBound = 0;
            var estimate = Math.Max(lowerBound, _finishedExtractionBytes);
            if (estimate > _totalLen) estimate = _totalLen;
            if (estimate > _extractionDone) _extractionDone = estimate;

            var p = _last ?? new InstallProgress();
            p.HasProgress = true;
            p.TotalBytes = _totalLen;
            p.ExtractionDone = _extractionDone;
            p.RemainingBytes = Math.Max(0, _totalLen - _extractionDone);
            p.SpeedBytesPerSec = 0d;
            FillRatio(p, _extractionDone, _totalLen);
            _last = p;
            return p;
        }

        private static void FillRatio(InstallProgress p, long extractionDone, long totalLen)
        {
            var ratio = totalLen > 0 ? (double)extractionDone / totalLen : 0.0;
            if (ratio < 0) ratio = 0;
            if (ratio > 1) ratio = 1;
            // The real share of bytes extracted, not a phase-scaled guess.
            // The helper caps this just below 100 while files are installing
            // so 100% is reserved for the final Done phase.
            var percent = ratio * 100.0;
            p.Percent = percent;
            var val = (int)Math.Round(percent * 10.0);
            if (val < 0) val = 0;
            if (val > 1000) val = 1000;
            p.BarValue = val;
        }

        private void AddSample(double now, long bytes)
        {
            var s = new Sample();
            s.Time = now;
            s.Bytes = bytes;
            if (_samples.Count > 0)
            {
                var lastSample = _samples[_samples.Count - 1];
                if (bytes > lastSample.Bytes)
                {
                    _lastGrowthSeconds = now;
                }

                if (now - lastSample.Time < 0.05) return;
                if (now < lastSample.Time) now = lastSample.Time;
                s.Time = now;
            }
            else if (bytes > 0)
            {
                _lastGrowthSeconds = now;
            }

            _samples.Add(s);
            while (_samples.Count > 2 && now - _samples[0].Time > SpeedWindowSeconds) _samples.RemoveAt(0);
        }

        private double ComputeSpeed(double now)
        {
            if (_samples.Count >= 2)
            {
                var lastSample = _samples[_samples.Count - 1];
                var start = 0;
                // Ignore leading idle samples (before extraction actually
                // moved) so the rate is not dragged down right after setup.
                while (start + 1 < _samples.Count - 1 && _samples[start + 1].Bytes == _samples[start].Bytes)
                {
                    start++;
                }

                var first = _samples[start];
                var dt = lastSample.Time - first.Time;
                var db = (double)(lastSample.Bytes - first.Bytes);
                if (dt >= 0.4 && db > 0)
                {
                    var raw = db / dt;
                    if (raw > 0d)
                    {
                        _lastValidSpeed = raw;
                        return raw;
                    }
                }
            }

            // During brief stalls (for example while a large file is being
            // finalized) keep the last real rate so the ETA stays numeric
            // instead of flickering back to "Estimating ETA…".
            if (_lastValidSpeed > 0d && _extractionDone > 0 && _lastGrowthSeconds > 0d)
            {
                if (now - _lastGrowthSeconds <= SpeedHoldSeconds)
                {
                    return _lastValidSpeed;
                }
            }

            return 0.0;
        }
    }

    internal static class NativeConsole
    {
        public const int BufferWidth = 180;
        public const int BufferHeight = 60;
        public const uint GENERIC_READ = 0x80000000u;
        public const uint GENERIC_WRITE = 0x40000000u;
        public const uint FILE_SHARE_READ = 1u;
        public const uint FILE_SHARE_WRITE = 2u;
        public const uint CONSOLE_TEXTMODE_BUFFER = 1u;
        public const uint HANDLE_FLAG_INHERIT = 1u;
        public const int STARTF_USESTDHANDLES = 0x100;
        public const uint WAIT_OBJECT_0 = 0u;
        public const uint WAIT_TIMEOUT = 0x102u;
        public const uint WAIT_FAILED = 0xFFFFFFFFu;
        public const uint INFINITE = 0xFFFFFFFFu;

        [StructLayout(LayoutKind.Sequential)]
        public struct COORD
        {
            public short X;
            public short Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SMALL_RECT
        {
            public short Left;
            public short Top;
            public short Right;
            public short Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct CONSOLE_SCREEN_BUFFER_INFO
        {
            public COORD dwSize;
            public COORD dwCursorPosition;
            public ushort wAttributes;
            public SMALL_RECT srWindow;
            public COORD dwMaximumWindowSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SECURITY_ATTRIBUTES
        {
            public int nLength;
            public IntPtr lpSecurityDescriptor;
            public bool bInheritHandle;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct STARTUPINFO
        {
            public int cb;
            public IntPtr lpReserved;
            public IntPtr lpDesktop;
            public IntPtr lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AllocConsole();

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool FreeConsole();

        [DllImport("kernel32.dll")]
        public static extern IntPtr GetConsoleWindow();

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateConsoleScreenBuffer(uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwFlags, IntPtr lpScreenBufferData);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetConsoleActiveScreenBuffer(IntPtr hConsoleOutput);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetConsoleScreenBufferSize(IntPtr hConsoleOutput, COORD dwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetConsoleWindowInfo(IntPtr hConsoleOutput, bool bAbsolute, ref SMALL_RECT lpConsoleWindow);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetConsoleScreenBufferInfo(IntPtr hConsoleOutput, out CONSOLE_SCREEN_BUFFER_INFO lpConsoleScreenBufferInfo);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool ReadConsoleOutputCharacterW(IntPtr hConsoleOutput, StringBuilder lpCharacter, uint nLength, COORD dwReadCoord, out uint lpNumberOfCharsRead);

        [DllImport("kernel32.dll")]
        public static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, int nSize);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool CreateProcessW(string lpApplicationName, string lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory, ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);
    }

    /// <summary>
    /// Runs the engine with plain redirected pipes. Used as the fallback when
    /// the hidden console screen buffer cannot be created.
    /// </summary>
    internal sealed class EngineProcess
    {
        private readonly object _gate = new object();
        private Process _process;
        private int _pid;
        private bool _cancelRequested;

        public int ProcessId
        {
            get { lock (_gate) { return _pid; } }
        }

        public bool Start(string exePath, string args, string workDir, Action<string> onLine, Action<int, bool> onExit)
        {
            var psi = new ProcessStartInfo();
            psi.FileName = exePath;
            psi.Arguments = args;
            psi.WorkingDirectory = workDir;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = new UTF8Encoding(false);
            psi.StandardErrorEncoding = new UTF8Encoding(false);
            var p = new Process();
            p.StartInfo = psi;
            DataReceivedEventHandler handler = delegate(object s, DataReceivedEventArgs e)
            {
                if (e.Data == null) return;
                var line = LineCleaner.Clean(e.Data);
                if (line == null) return;
                try { onLine(line); } catch { }
            };
            p.OutputDataReceived += handler;
            p.ErrorDataReceived += handler;
            try
            {
                if (!p.Start()) return false;
            }
            catch (Exception)
            {
                return false;
            }

            lock (_gate)
            {
                _process = p;
                _pid = p.Id;
            }

            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            var waiter = new Thread(delegate()
            {
                var code = -1;
                try
                {
                    p.WaitForExit(); // also waits for the async output handlers to finish
                    code = p.ExitCode;
                }
                catch (Exception)
                {
                    // Keep the unknown exit code.
                }

                bool cancelled;
                lock (_gate) { cancelled = _cancelRequested; }
                try { onExit(code, cancelled); } catch { }
            });
            waiter.IsBackground = true;
            waiter.Start();
            return true;
        }

        public void RequestCancel()
        {
            int id;
            lock (_gate)
            {
                _cancelRequested = true;
                id = _pid;
            }

            if (id == 0) return;
            EngineHelpers.TaskKillTree(id, 5000);
        }

        public void KillNow()
        {
            int id;
            Process p;
            lock (_gate)
            {
                _cancelRequested = true;
                id = _pid;
                p = _process;
            }

            if (p == null) return;
            if (id != 0) EngineHelpers.TaskKillTree(id, 5000);
            try { if (!p.HasExited) p.Kill(); } catch (Exception) { }
            try { p.WaitForExit(3000); } catch (Exception) { }
        }
    }

    /// <summary>
    /// Starts the engine with stderr attached to a hidden console screen buffer (so its live bars
    /// are drawn), scrapes logs and bars, and reports exit. Falls back to plain pipes if the console
    /// cannot be set up.
    /// </summary>
    internal sealed class ProgressEngineProcess
    {
        private const int PollMs = 200;

        private readonly object _gate = new object();
        private readonly object _stdoutGate = new object();
        private readonly List<string> _stdoutLines = new List<string>();
        private EngineProcess _fallback;
        private int _pid;
        private IntPtr _hProcess = IntPtr.Zero;
        private IntPtr _hBuf = IntPtr.Zero;
        private bool _consoleAllocated;
        private bool _cancelRequested;
        private bool _usedConsoleCapture;
        private Thread _stdoutThread;
        private SafeFileHandle _stdoutSafe;
        private string _lastRawScreen;

        public bool UsedConsoleCapture
        {
            get { return _usedConsoleCapture; }
        }

        public int ProcessId
        {
            get
            {
                lock (_gate)
                {
                    if (_pid != 0)
                    {
                        return _pid;
                    }

                    return _fallback != null ? _fallback.ProcessId : 0;
                }
            }
        }

        public bool Start(string exePath, string args, string workDir, Action<string> onLine, Action<IList<EngineBar>> onBars, Action<int, bool> onExit)
        {
            var started = false;
            try
            {
                started = StartConsole(exePath, args, workDir, onLine, onBars, onExit);
            }
            catch (Exception)
            {
                started = false;
            }

            if (started) return true;

            CleanupConsole();
            _usedConsoleCapture = false;
            var fb = new EngineProcess();
            lock (_gate) { _fallback = fb; }
            var ok = false;
            try
            {
                ok = fb.Start(exePath, args, workDir, onLine, onExit);
            }
            catch (Exception)
            {
                ok = false;
            }

            if (!ok)
            {
                lock (_gate) { _fallback = null; }
                return false;
            }

            return true;
        }

        private bool StartConsole(string exePath, string args, string workDir, Action<string> onLine, Action<IList<EngineBar>> onBars, Action<int, bool> onExit)
        {
            NativeConsole.FreeConsole();
            if (!NativeConsole.AllocConsole()) return false;
            _consoleAllocated = true;
            var cw = NativeConsole.GetConsoleWindow();
            if (cw != IntPtr.Zero) NativeConsole.ShowWindow(cw, 0);

            var buf = NativeConsole.CreateConsoleScreenBuffer(
                NativeConsole.GENERIC_READ | NativeConsole.GENERIC_WRITE,
                NativeConsole.FILE_SHARE_READ | NativeConsole.FILE_SHARE_WRITE,
                IntPtr.Zero, NativeConsole.CONSOLE_TEXTMODE_BUFFER, IntPtr.Zero);
            if (buf == IntPtr.Zero || buf == new IntPtr(-1)) return false;
            _hBuf = buf;
            if (!NativeConsole.SetConsoleActiveScreenBuffer(_hBuf)) return false;

            var wantW = NativeConsole.BufferWidth;
            var wantH = NativeConsole.BufferHeight;
            NativeConsole.CONSOLE_SCREEN_BUFFER_INFO current;
            if (NativeConsole.GetConsoleScreenBufferInfo(_hBuf, out current))
            {
                // Never shrink a console that is already larger than our target (shrinking below
                // the window size fails); just use its real dimensions.
                if (current.dwSize.X > wantW) wantW = current.dwSize.X;
                if (current.dwSize.Y > wantH) wantH = current.dwSize.Y;
            }

            var size = new NativeConsole.COORD();
            size.X = (short)wantW;
            size.Y = (short)wantH;
            var sized = false;
            for (var i = 0; i < 12; i++)
            {
                NativeConsole.SetConsoleScreenBufferSize(_hBuf, size);
                NativeConsole.CONSOLE_SCREEN_BUFFER_INFO info;
                if (NativeConsole.GetConsoleScreenBufferInfo(_hBuf, out info)
                    && info.dwSize.X >= wantW
                    && info.dwSize.Y >= wantH)
                {
                    // The window cannot be taller/wider than the display allows. The bars use
                    // the window width; the buffer keeps the log history, so only require a
                    // reasonably wide window and at least a few visible rows.
                    var maxW = info.dwMaximumWindowSize.X;
                    var maxH = info.dwMaximumWindowSize.Y;
                    if (maxW > NativeConsole.BufferWidth) maxW = NativeConsole.BufferWidth;
                    if (maxH > NativeConsole.BufferHeight) maxH = NativeConsole.BufferHeight;
                    if (maxW >= 100 && maxH >= 20)
                    {
                        var rect = new NativeConsole.SMALL_RECT();
                        rect.Left = 0;
                        rect.Top = 0;
                        rect.Right = (short)(maxW - 1);
                        rect.Bottom = (short)(maxH - 1);
                        NativeConsole.SetConsoleWindowInfo(_hBuf, true, ref rect);
                        Thread.Sleep(40);
                        NativeConsole.CONSOLE_SCREEN_BUFFER_INFO after;
                        if (NativeConsole.GetConsoleScreenBufferInfo(_hBuf, out after)
                            && after.dwSize.X >= NativeConsole.BufferWidth
                            && after.dwSize.Y >= NativeConsole.BufferHeight
                            && (after.srWindow.Right - after.srWindow.Left + 1) >= 100
                            && (after.srWindow.Bottom - after.srWindow.Top + 1) >= 20)
                        {
                            sized = true;
                            break;
                        }
                    }
                }

                Thread.Sleep(60);
            }

            if (cw != IntPtr.Zero) NativeConsole.ShowWindow(cw, 0);
            if (!sized) return false;
            NativeConsole.SetConsoleMode(_hBuf, 7u);
            NativeConsole.SetHandleInformation(_hBuf, NativeConsole.HANDLE_FLAG_INHERIT, NativeConsole.HANDLE_FLAG_INHERIT);

            var sa = new NativeConsole.SECURITY_ATTRIBUTES();
            sa.nLength = Marshal.SizeOf(typeof(NativeConsole.SECURITY_ATTRIBUTES));
            sa.bInheritHandle = false;
            IntPtr hRead = IntPtr.Zero;
            IntPtr hWrite = IntPtr.Zero;
            if (!NativeConsole.CreatePipe(out hRead, out hWrite, ref sa, 0)) return false;
            var processCreated = false;
            try
            {
                if (!NativeConsole.SetHandleInformation(hWrite, NativeConsole.HANDLE_FLAG_INHERIT, NativeConsole.HANDLE_FLAG_INHERIT)) return false;

                var si = new NativeConsole.STARTUPINFO();
                si.cb = Marshal.SizeOf(typeof(NativeConsole.STARTUPINFO));
                si.dwFlags = NativeConsole.STARTF_USESTDHANDLES;
                si.hStdInput = NativeConsole.GetStdHandle(-10);
                si.hStdOutput = hWrite;
                si.hStdError = _hBuf;
                NativeConsole.PROCESS_INFORMATION pi;
                var cmdLine = EngineHelpers.QuoteArg(exePath) + (string.IsNullOrEmpty(args) ? "" : " " + args);
                var ok = NativeConsole.CreateProcessW(exePath, cmdLine, IntPtr.Zero, IntPtr.Zero, true, 0u, IntPtr.Zero, workDir, ref si, out pi);
                if (!ok) return false;
                processCreated = true;
                NativeConsole.CloseHandle(hWrite);
                hWrite = IntPtr.Zero;
                NativeConsole.CloseHandle(pi.hThread);

                var safeRead = new SafeFileHandle(hRead, true);
                hRead = IntPtr.Zero;
                _stdoutSafe = safeRead;
                lock (_gate)
                {
                    _pid = pi.dwProcessId;
                    _hProcess = pi.hProcess;
                }

                _usedConsoleCapture = true;

                _stdoutThread = new Thread(delegate()
                {
                    try
                    {
                        using (var fs = new FileStream(safeRead, FileAccess.Read, 4096, false))
                        using (var sr = new StreamReader(fs, new UTF8Encoding(false), false, 4096))
                        {
                            string l;
                            while ((l = sr.ReadLine()) != null)
                            {
                                lock (_stdoutGate) { _stdoutLines.Add(l); }
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // Pipe reader ends when the engine closes its stdout.
                    }
                });
                _stdoutThread.IsBackground = true;
                _stdoutThread.Start();

                var worker = new Thread(delegate() { ConsoleWorker(onLine, onBars, onExit); });
                worker.IsBackground = true;
                worker.Start();
                return true;
            }
            finally
            {
                if (hWrite != IntPtr.Zero) NativeConsole.CloseHandle(hWrite);
                if (hRead != IntPtr.Zero) NativeConsole.CloseHandle(hRead);
                if (!processCreated) CleanupConsole();
            }
        }

        private void ConsoleWorker(Action<string> onLine, Action<IList<EngineBar>> onBars, Action<int, bool> onExit)
        {
            var exitCode = -1;
            bool cancelled;
            IntPtr proc;
            lock (_gate) { proc = _hProcess; }
            _lastRawScreen = null;
            try
            {
                var scraper = new ScreenLogScraper();
                while (true)
                {
                    var w = NativeConsole.WaitForSingleObject(proc, (uint)PollMs);
                    if (w == NativeConsole.WAIT_OBJECT_0) break;
                    if (w == NativeConsole.WAIT_FAILED) break;
                    var frame = CaptureFrame();
                    if (frame != null) EmitFrame(frame, scraper, onLine, onBars);
                }

                var finalFrame = CaptureFrame();
                if (finalFrame != null) EmitFrame(finalFrame, scraper, onLine, onBars);
                var tail = new List<string>();
                scraper.Flush(tail);
                EmitLines(tail, onLine);
                JoinStdoutReader();
                var outLines = new List<string>();
                lock (_stdoutGate)
                {
                    outLines.AddRange(_stdoutLines);
                    _stdoutLines.Clear();
                }

                EmitLines(outLines, onLine);
                uint code;
                if (NativeConsole.GetExitCodeProcess(proc, out code)) exitCode = unchecked((int)code);
            }
            catch (Exception)
            {
                int id;
                lock (_gate) { id = _pid; }
                if (id != 0 && proc != IntPtr.Zero && NativeConsole.WaitForSingleObject(proc, 0) != NativeConsole.WAIT_OBJECT_0)
                {
                    try { EngineHelpers.TaskKillTree(id, 5000); } catch (Exception) { }
                    exitCode = -1;
                }
            }
            finally
            {
                lock (_gate) { cancelled = _cancelRequested; }
                CleanupConsole();
            }

            try { onExit(exitCode, cancelled); } catch (Exception) { }
        }

        private ScreenFrame CaptureFrame()
        {
            var buf = _hBuf;
            if (buf == IntPtr.Zero) return null;
            NativeConsole.CONSOLE_SCREEN_BUFFER_INFO info;
            if (!NativeConsole.GetConsoleScreenBufferInfo(buf, out info)) return null;
            int w = info.dwSize.X;
            int h = info.dwSize.Y;
            if (w <= 0 || h <= 0) return null;
            var count = w * h;
            var sb = new StringBuilder(count + 16);
            uint read;
            if (!NativeConsole.ReadConsoleOutputCharacterW(buf, sb, (uint)count, new NativeConsole.COORD(), out read))
            {
                return null;
            }

            var all = sb.ToString();
            if (all.Length < count) all = all.PadRight(count);
            // Most polls see the exact same screen. Skip parsing and callbacks
            // then, which keeps the helper's CPU and I/O cost low while the
            // engine is doing heavy unpacking.
            if (string.Equals(all, _lastRawScreen, StringComparison.Ordinal))
            {
                return null;
            }

            _lastRawScreen = all;
            var rows = new List<string>(h);
            for (var y = 0; y < h; y++) rows.Add(all.Substring(y * w, w));
            return EngineScreenParser.Parse(rows, w, h);
        }

        private void EmitFrame(ScreenFrame frame, ScreenLogScraper scraper, Action<string> onLine, Action<IList<EngineBar>> onBars)
        {
            var lines = new List<string>();
            scraper.Process(frame, lines);
            EmitLines(lines, onLine);
            if (frame.Bars.Count > 0 && onBars != null)
            {
                try { onBars(frame.Bars); } catch (Exception) { }
            }
        }

        private void EmitLines(IList<string> lines, Action<string> onLine)
        {
            if (onLine == null) return;
            for (var i = 0; i < lines.Count; i++)
            {
                var clean = LineCleaner.Clean(lines[i]);
                if (clean == null) continue;
                try { onLine(clean); } catch (Exception) { }
            }
        }

        private void JoinStdoutReader()
        {
            var t = _stdoutThread;
            if (t != null && t != Thread.CurrentThread)
            {
                try { t.Join(3000); } catch (Exception) { }
                if (t.IsAlive && _stdoutSafe != null)
                {
                    try { _stdoutSafe.Close(); } catch (Exception) { }
                    try { t.Join(500); } catch (Exception) { }
                }
            }
        }

        private void CleanupConsole()
        {
            IntPtr proc;
            IntPtr buf;
            bool hadConsole;
            lock (_gate)
            {
                proc = _hProcess;
                _hProcess = IntPtr.Zero;
                _pid = 0;
                buf = _hBuf;
                _hBuf = IntPtr.Zero;
                hadConsole = _consoleAllocated;
                _consoleAllocated = false;
            }

            if (proc != IntPtr.Zero) { try { NativeConsole.CloseHandle(proc); } catch (Exception) { } }
            if (buf != IntPtr.Zero) { try { NativeConsole.CloseHandle(buf); } catch (Exception) { } }
            if (hadConsole) { try { NativeConsole.FreeConsole(); } catch (Exception) { } }
        }

        public void RequestCancel()
        {
            int id;
            EngineProcess fb;
            lock (_gate)
            {
                _cancelRequested = true;
                id = _pid;
                fb = _fallback;
            }

            if (fb != null)
            {
                fb.RequestCancel();
                return;
            }

            if (id != 0) EngineHelpers.TaskKillTree(id, 5000);
        }

        public void KillNow()
        {
            int id;
            IntPtr proc;
            EngineProcess fb;
            lock (_gate)
            {
                _cancelRequested = true;
                id = _pid;
                proc = _hProcess;
                fb = _fallback;
            }

            if (fb != null)
            {
                fb.KillNow();
                return;
            }

            if (id != 0) EngineHelpers.TaskKillTree(id, 5000);
            if (proc != IntPtr.Zero)
            {
                try
                {
                    if (NativeConsole.WaitForSingleObject(proc, 0) != NativeConsole.WAIT_OBJECT_0)
                    {
                        NativeConsole.TerminateProcess(proc, 1u);
                        NativeConsole.WaitForSingleObject(proc, 3000u);
                    }
                }
                catch (Exception)
                {
                    // Best effort only.
                }
            }
        }
    }
}
