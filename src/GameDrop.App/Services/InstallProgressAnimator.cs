using System;

namespace GameDrop.App.Services
{
    /// <summary>
    /// Smooths installation progress for the UI. The helper reports a new
    /// percentage a few times per second, so the bar eases toward that real
    /// target instead of jumping. It never invents progress ahead of the last
    /// reported value: a stalled install holds its honest percentage until
    /// new data arrives, and 100% is only shown for the final phase. The
    /// displayed value is monotonic, clamped to 0–100 and never passes the
    /// cap of its current phase. The ETA counts down every tick and is held
    /// across brief gaps in the helper reports while files are installing.
    /// </summary>
    public sealed class InstallProgressAnimator
    {
        private const double MaxTickSeconds = 1.0;
        private const double EtaResolutionTolerance = 0.0001d;
        private const double SettleTolerance = 0.002d;

        // A single dip in the installer's speed window can make its raw ETA
        // jump by hours or even days. Estimates above this many seconds are
        // never displayed, and a jump above the previous estimate is only
        // accepted when it is plausible or persists for a while.
        private const double MaxEtaSeconds = 86400d;
        private const double EtaSpikeFactor = 4d;
        private const double EtaSpikeAllowanceSeconds = 120d;
        private const double EtaSlowdownPersistSeconds = 20d;
        private const double StalledAfterSeconds = 30d;

        private bool _hasTarget;
        private double _target;
        private string _phase = InstallPhases.Starting;
        private double _displayed;
        private DateTime _lastTickUtc;
        private bool _hasEta;
        private double _etaBaseSeconds;
        private DateTime _etaReceivedUtc;
        private DateTime _lastProgressChangeUtc;
        private bool _hasRejectedEta;
        private double _rejectedEtaValue;
        private DateTime _rejectedEtaSinceUtc;

        public double Displayed
        {
            get { return _displayed; }
        }

        public string Phase
        {
            get { return _phase ?? InstallPhases.Starting; }
        }

        public bool HasTarget
        {
            get { return _hasTarget; }
        }

        /// <summary>
        /// True after an implausible ETA spike was ignored. Used to show a calm
        /// "estimating" label instead of a frozen zero once the old estimate runs out.
        /// </summary>
        public bool HasRejectedEtaSpike
        {
            get { return _hasRejectedEta; }
        }

        /// <summary>
        /// Clears everything for a new installation.
        /// </summary>
        public void Reset(DateTime utcNow)
        {
            _displayed = 0d;
            _hasTarget = false;
            _target = 0d;
            _phase = InstallPhases.Starting;
            _lastTickUtc = utcNow;
            _hasEta = false;
            _etaBaseSeconds = 0d;
            _etaReceivedUtc = utcNow;
            _lastProgressChangeUtc = utcNow;
            _hasRejectedEta = false;
            _rejectedEtaValue = 0d;
            _rejectedEtaSinceUtc = utcNow;
        }

        /// <summary>
        /// True when the install is in a file-writing phase and has not
        /// reported any forward progress for a while. Only then does the UI
        /// offer calm reassurance instead of alarming the user.
        /// </summary>
        public bool IsProgressStalled(DateTime utcNow)
        {
            var phase = _phase ?? InstallPhases.Starting;
            if (phase != InstallPhases.Installing && phase != InstallPhases.Extracting)
            {
                return false;
            }

            return (utcNow - _lastProgressChangeUtc).TotalSeconds >= StalledAfterSeconds;
        }

        /// <summary>
        /// Takes the latest values reported by the job. A null target holds
        /// the bar at its last reported value; a lower target than before is
        /// ignored so the bar never moves backwards. The ETA keeps counting
        /// down between updates and is kept across brief null reports while
        /// files are still being installed. Other phases clear it so labels
        /// such as "Almost done" appear immediately.
        /// </summary>
        public void Update(double? targetPercent, string phase, int? etaSeconds, DateTime utcNow)
        {
            var normalizedPhase = NormalizePhase(phase);
            if (!string.Equals(_phase, normalizedPhase, StringComparison.Ordinal))
            {
                _phase = normalizedPhase;
                _lastProgressChangeUtc = utcNow;
            }

            if (targetPercent.HasValue
                && !double.IsNaN(targetPercent.Value)
                && !double.IsInfinity(targetPercent.Value))
            {
                var value = Clamp(targetPercent.Value, 0d, 100d);
                if (!_hasTarget)
                {
                    _hasTarget = true;
                    _target = value;
                    _lastProgressChangeUtc = utcNow;
                    if (value > _displayed)
                    {
                        _displayed = value;
                    }
                }
                else if (value > _target + EtaResolutionTolerance)
                {
                    _target = value;
                    _lastProgressChangeUtc = utcNow;
                }
            }

            if (etaSeconds.HasValue && etaSeconds.Value >= 0)
            {
                var candidate = (double)etaSeconds.Value;
                if (!_hasEta)
                {
                    if (candidate <= MaxEtaSeconds)
                    {
                        _hasEta = true;
                        _etaBaseSeconds = candidate;
                        _etaReceivedUtc = utcNow;
                        _hasRejectedEta = false;
                    }
                    else
                    {
                        NoteRejectedEta(candidate, utcNow);
                    }
                }
                else if (Math.Abs(_etaBaseSeconds - candidate) <= EtaResolutionTolerance)
                {
                    // Same estimate as before: keep the original receive time
                    // so the countdown continues smoothly.
                    _hasRejectedEta = false;
                }
                else if (IsPlausibleEta(candidate, utcNow))
                {
                    _hasEta = true;
                    _etaBaseSeconds = candidate;
                    _etaReceivedUtc = utcNow;
                    _hasRejectedEta = false;
                }
                else
                {
                    // Ignore the spike and let the previous estimate keep
                    // counting down instead of showing an alarming jump.
                    NoteRejectedEta(candidate, utcNow);
                }
            }
            else
            {
                var holdEta = normalizedPhase == InstallPhases.Installing
                    || normalizedPhase == InstallPhases.Extracting;
                if (!holdEta)
                {
                    _hasEta = false;
                    _etaBaseSeconds = 0d;
                    _etaReceivedUtc = utcNow;
                    _hasRejectedEta = false;
                }
            }
        }

        private void NoteRejectedEta(double candidate, DateTime utcNow)
        {
            if (!_hasRejectedEta
                || Math.Abs(_rejectedEtaValue - candidate) > Math.Max(10d, candidate * 0.25d))
            {
                _hasRejectedEta = true;
                _rejectedEtaValue = candidate;
                _rejectedEtaSinceUtc = utcNow;
            }
        }

        private bool IsPlausibleEta(double candidate, DateTime utcNow)
        {
            if (candidate > MaxEtaSeconds)
            {
                return false;
            }

            var elapsed = (utcNow - _etaReceivedUtc).TotalSeconds;
            if (elapsed < 0d)
            {
                elapsed = 0d;
            }

            var remaining = Math.Max(0d, _etaBaseSeconds - elapsed);
            var reference = Math.Max(_etaBaseSeconds, remaining);
            var ceiling = reference * EtaSpikeFactor + EtaSpikeAllowanceSeconds;
            if (candidate <= ceiling)
            {
                return true;
            }

            // A real slowdown keeps reporting the higher estimate. Accept it
            // only after it has been reported consistently for a while.
            return _hasRejectedEta
                && Math.Abs(_rejectedEtaValue - candidate) <= Math.Max(10d, candidate * 0.25d)
                && (utcNow - _rejectedEtaSinceUtc).TotalSeconds >= EtaSlowdownPersistSeconds;
        }

        /// <summary>
        /// Advances the animation to <paramref name="utcNow"/>. Call this on a
        /// short UI timer (about every 100 ms) while an installation is active.
        /// </summary>
        public void Tick(DateTime utcNow)
        {
            var dt = (utcNow - _lastTickUtc).TotalSeconds;
            _lastTickUtc = utcNow;
            if (dt <= 0d)
            {
                return;
            }

            if (dt > MaxTickSeconds)
            {
                dt = MaxTickSeconds;
            }

            var phase = _phase ?? InstallPhases.Starting;
            var cap = PhaseCap(phase);
            var effectiveTarget = _hasTarget ? Math.Min(_target, cap) : _displayed;

            // Only ease toward the last percentage the helper actually
            // reported. Never creep ahead of it: when the target stalls, the
            // bar honestly holds its position until new progress arrives.
            double next = _displayed;
            if (_hasTarget && _displayed < effectiveTarget)
            {
                var diff = effectiveTarget - _displayed;
                var ease = diff * Math.Min(1d, dt * 3.2d);
                var minimum = Math.Min(0.25d * dt, diff);
                var step = Math.Min(diff, Math.Max(ease, minimum));
                next = _displayed + step;
            }

            if (next < _displayed)
            {
                next = _displayed;
            }

            // Once the bar is within a hair of the last reported value, settle
            // exactly on it so a stalled job holds a steady number instead of
            // drifting asymptotically toward the target.
            if (_hasTarget && next < effectiveTarget && effectiveTarget - next <= SettleTolerance)
            {
                next = effectiveTarget;
            }

            if (next > 100d)
            {
                next = 100d;
            }

            _displayed = next;
        }

        /// <summary>
        /// Remaining seconds for the live countdown, or null when no ETA has
        /// been reported.
        /// </summary>
        public int? EtaSecondsRemaining(DateTime utcNow)
        {
            if (!_hasEta)
            {
                return null;
            }

            var elapsed = (utcNow - _etaReceivedUtc).TotalSeconds;
            if (elapsed < 0d)
            {
                elapsed = 0d;
            }

            var remaining = _etaBaseSeconds - elapsed;
            if (remaining <= 0d)
            {
                return 0;
            }

            if (remaining >= int.MaxValue)
            {
                return int.MaxValue;
            }

            return (int)Math.Ceiling(remaining);
        }

        public static string NormalizePhase(string phase)
        {
            if (string.IsNullOrWhiteSpace(phase))
            {
                return InstallPhases.Starting;
            }

            var value = phase.Trim().ToLowerInvariant();
            switch (value)
            {
                case InstallPhases.Starting:
                case InstallPhases.Installing:
                case InstallPhases.Extracting:
                case InstallPhases.Checking:
                case InstallPhases.Runtimes:
                case InstallPhases.Dependencies:
                case InstallPhases.Finalizing:
                case InstallPhases.Cancelling:
                    return value;
                default:
                    return InstallPhases.Installing;
            }
        }

        private static double PhaseCap(string phase)
        {
            switch (phase)
            {
                case InstallPhases.Starting:
                    return 3.0d;
                case InstallPhases.Installing:
                    return 98.5d;
                case InstallPhases.Extracting:
                    return 99.2d;
                case InstallPhases.Checking:
                    return 99.2d;
                case InstallPhases.Runtimes:
                    return 99.6d;
                case InstallPhases.Dependencies:
                    return 99.4d;
                case InstallPhases.Finalizing:
                    return 100d;
                case InstallPhases.Cancelling:
                    return 99.2d;
                default:
                    return 98.5d;
            }
        }

        private static double Clamp(double value, double min, double max)
        {
            if (value < min)
            {
                return min;
            }

            if (value > max)
            {
                return max;
            }

            return value;
        }
    }
}
