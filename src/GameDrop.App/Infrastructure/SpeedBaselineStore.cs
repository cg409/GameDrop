using System;
using System.IO;
using System.Text;
using GameDrop.App.Services;
using Newtonsoft.Json;

namespace GameDrop.App.Infrastructure
{
    internal sealed class SpeedBaselineRecord
    {
        public double AverageBytesPerSecond { get; set; }
        public int SampleCount { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    /// <summary>
    /// Remembers the user's usual download throughput so "slow" can be
    /// explained relative to their own connection instead of a fixed number.
    /// New highs are adopted quickly while a slow burst lowers the baseline
    /// only very gradually, so one slow swarm never makes slow downloads look
    /// normal. Saving is best-effort and a missing file simply means no
    /// baseline has been learned yet.
    /// </summary>
    public sealed class SpeedBaselineStore
    {
        // Rise quickly when the connection proves it can go faster, but decay
        // very slowly (roughly a 20-minute half-life at one sample per 4 s) so
        // one slow swarm never drags the baseline down and hides the problem.
        private const double RiseAlpha = 0.25d;
        private const double FallAlpha = 0.002d;

        private readonly string _path;
        private readonly IAppLogger _logger;
        private readonly object _sync = new object();
        private double _averageBytesPerSecond;
        private int _sampleCount;
        private DateTimeOffset _updatedAt;
        private bool _saveFailureLogged;

        public SpeedBaselineStore(string path, IAppLogger logger)
        {
            _path = string.IsNullOrWhiteSpace(path) ? null : path;
            _logger = logger ?? NullAppLogger.Instance;
            _updatedAt = DateTimeOffset.Now;
        }

        public double AverageBytesPerSecond
        {
            get
            {
                lock (_sync)
                {
                    return _averageBytesPerSecond;
                }
            }
        }

        public int SampleCount
        {
            get
            {
                lock (_sync)
                {
                    return _sampleCount;
                }
            }
        }

        public DateTimeOffset UpdatedAt
        {
            get
            {
                lock (_sync)
                {
                    return _updatedAt;
                }
            }
        }

        public bool HasBaseline
        {
            get
            {
                lock (_sync)
                {
                    return _sampleCount > 0
                        && _averageBytesPerSecond > 0d
                        && !double.IsNaN(_averageBytesPerSecond)
                        && !double.IsInfinity(_averageBytesPerSecond);
                }
            }
        }

        /// <summary>
        /// Reads the persisted baseline. Missing, unreadable or invalid files
        /// are treated as "no baseline yet".
        /// </summary>
        public void Load()
        {
            if (_path == null)
            {
                return;
            }

            lock (_sync)
            {
                try
                {
                    if (!File.Exists(_path))
                    {
                        return;
                    }

                    var json = File.ReadAllText(_path, Encoding.UTF8);
                    var record = JsonConvert.DeserializeObject<SpeedBaselineRecord>(json);
                    if (record == null)
                    {
                        return;
                    }

                    var average = record.AverageBytesPerSecond;
                    var samples = record.SampleCount;
                    if (double.IsNaN(average) || double.IsInfinity(average) || average < 0d)
                    {
                        average = 0d;
                    }

                    if (samples < 0)
                    {
                        samples = 0;
                    }

                    if (average <= 0d || samples == 0)
                    {
                        _averageBytesPerSecond = 0d;
                        _sampleCount = 0;
                        return;
                    }

                    _averageBytesPerSecond = average;
                    _sampleCount = samples;
                    _updatedAt = record.UpdatedAt;
                }
                catch (Exception exception)
                {
                    _logger.Warn("Downloads", "The saved connection speed baseline could not be read.", exception);
                }
            }
        }

        /// <summary>
        /// Feeds one aggregate download-rate sample into the learned baseline.
        /// Non-positive or non-finite samples are ignored.
        /// </summary>
        public void Record(double bytesPerSecond, DateTimeOffset now)
        {
            if (double.IsNaN(bytesPerSecond)
                || double.IsInfinity(bytesPerSecond)
                || bytesPerSecond <= 0d)
            {
                return;
            }

            lock (_sync)
            {
                if (_sampleCount == 0 || _averageBytesPerSecond <= 0d)
                {
                    _averageBytesPerSecond = bytesPerSecond;
                }
                else
                {
                    var alpha = bytesPerSecond >= _averageBytesPerSecond ? RiseAlpha : FallAlpha;
                    _averageBytesPerSecond += alpha * (bytesPerSecond - _averageBytesPerSecond);
                }

                if (_sampleCount < int.MaxValue)
                {
                    _sampleCount++;
                }

                _updatedAt = now;
                SaveLocked();
            }
        }

        private void SaveLocked()
        {
            if (_path == null)
            {
                return;
            }

            try
            {
                var directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var record = new SpeedBaselineRecord
                {
                    AverageBytesPerSecond = _averageBytesPerSecond,
                    SampleCount = _sampleCount,
                    UpdatedAt = _updatedAt
                };
                var json = JsonConvert.SerializeObject(record, Formatting.Indented);
                var tempPath = _path + ".tmp";
                File.WriteAllText(tempPath, json, Encoding.UTF8);
                if (File.Exists(_path))
                {
                    File.Delete(_path);
                }

                File.Move(tempPath, _path);
                _saveFailureLogged = false;
            }
            catch (Exception exception)
            {
                if (!_saveFailureLogged)
                {
                    _saveFailureLogged = true;
                    _logger.Warn("Downloads", "The connection speed baseline could not be saved.", exception);
                }
            }
        }
    }
}
