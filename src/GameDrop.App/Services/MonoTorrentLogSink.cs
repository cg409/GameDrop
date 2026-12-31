using System;
using GameDrop.App.Infrastructure;
using MonoTorrent.Logging;

namespace GameDrop.App.Services
{
    /// <summary>
    /// Bridges MonoTorrent's internal logger into the GameDrop log file.
    /// MonoTorrent only logs tracker announces, peer connection attempts and
    /// handshake failures, which is exactly what is needed to diagnose a
    /// transfer that stays at 0 peers or 0 bytes per second.
    /// </summary>
    internal sealed class MonoTorrentLogSink : IRootLogger
    {
        private readonly IAppLogger _logger;

        public MonoTorrentLogSink(IAppLogger logger)
        {
            _logger = logger ?? NullAppLogger.Instance;
        }

        public void Info(string name, string message)
        {
            Write(name, message);
        }

        public void Debug(string name, string message)
        {
            Write(name, message);
        }

        public void Error(string name, string message)
        {
            _logger.Warn("BitTorrent", name + ": " + message);
        }

        private void Write(string name, string message)
        {
            // A busy public swarm can produce hundreds of "trying to connect"
            // lines per second. Tracker announces and handshake outcomes are
            // enough to diagnose a stalled transfer without flooding the log.
            if (message != null
                && (message.StartsWith("Trying to connect to", StringComparison.Ordinal)
                    || message.StartsWith("Sending handshake message", StringComparison.Ordinal)
                    || message.StartsWith("Closing connection", StringComparison.Ordinal)))
            {
                return;
            }

            _logger.Debug("BitTorrent", name + ": " + message);
        }
    }
}
