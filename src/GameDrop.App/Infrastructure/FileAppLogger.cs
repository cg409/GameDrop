using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace GameDrop.App.Infrastructure
{
    /// <summary>
    /// Simple, dependency-free rolling file logger. Logs never contain registry
    /// secrets or full environment dumps; callers control what is supplied.
    /// </summary>
    public sealed class FileAppLogger : IAppLogger
    {
        private readonly object _sync = new object();
        private readonly string _logDirectory;

        public FileAppLogger(string logDirectory)
        {
            if (string.IsNullOrWhiteSpace(logDirectory))
            {
                throw new ArgumentException("A log directory is required.", nameof(logDirectory));
            }

            _logDirectory = logDirectory;
            Directory.CreateDirectory(_logDirectory);
        }

        public void Info(string area, string message)
        {
            Write("INFO", area, message, null);
        }

        public void Warn(string area, string message, Exception exception = null)
        {
            Write("WARN", area, message, exception);
        }

        public void Error(string area, string message, Exception exception = null)
        {
            Write("ERROR", area, message, exception);
        }

        public void Debug(string area, string message)
        {
            Write("DEBUG", area, message, null);
        }

        private void Write(string level, string area, string message, Exception exception)
        {
            try
            {
                var now = DateTimeOffset.Now;
                var builder = new StringBuilder();
                builder.Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture));
                builder.Append(" [");
                builder.Append(level);
                builder.Append("] [");
                builder.Append(area ?? "app");
                builder.Append("] ");
                builder.Append(message ?? string.Empty);

                if (exception != null)
                {
                    builder.AppendLine();
                    builder.Append(exception);
                }

                builder.AppendLine();
                var file = Path.Combine(_logDirectory, "gamedrop-" + now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");

                lock (_sync)
                {
                    File.AppendAllText(file, builder.ToString(), Encoding.UTF8);
                }
            }
            catch
            {
                // Logging must never crash the application.
            }
        }
    }
}
