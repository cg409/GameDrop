using System;

namespace GameDrop.App.Infrastructure
{
    public interface IAppLogger
    {
        void Info(string area, string message);
        void Warn(string area, string message, Exception exception = null);
        void Error(string area, string message, Exception exception = null);
        void Debug(string area, string message);
    }

    public sealed class NullAppLogger : IAppLogger
    {
        public static readonly NullAppLogger Instance = new NullAppLogger();

        private NullAppLogger()
        {
        }

        public void Info(string area, string message)
        {
        }

        public void Warn(string area, string message, Exception exception = null)
        {
        }

        public void Error(string area, string message, Exception exception = null)
        {
        }

        public void Debug(string area, string message)
        {
        }
    }
}
