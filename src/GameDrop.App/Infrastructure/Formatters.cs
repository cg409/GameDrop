using System;
using System.Globalization;

namespace GameDrop.App.Infrastructure
{
    public static class Formatters
    {
        private static readonly string[] BinaryUnits = { "B", "KB", "MB", "GB", "TB", "PB" };

        public static string Bytes(ulong bytes)
        {
            if (bytes == 0)
            {
                return "0 B";
            }

            var value = (double)bytes;
            var unitIndex = 0;
            while (value >= 1024d && unitIndex < BinaryUnits.Length - 1)
            {
                value /= 1024d;
                unitIndex++;
            }

            var format = value >= 100d || unitIndex == 0 ? "0" : "0.#";
            return value.ToString(format, CultureInfo.CurrentCulture) + " " + BinaryUnits[unitIndex];
        }

        public static string Bytes(long bytes)
        {
            return bytes <= 0 ? "0 B" : Bytes((ulong)bytes);
        }

        public static string Bytes(int bytes)
        {
            return bytes <= 0 ? "0 B" : Bytes((ulong)bytes);
        }

        public static string Bytes(double bytes)
        {
            return bytes <= 0 ? "0 B" : Bytes((ulong)bytes);
        }

        public static string Percent(double value)
        {
            return value.ToString("0", CultureInfo.CurrentCulture) + "%";
        }

        /// <summary>
        /// Formats a transfer or extraction rate, for example "120 MB/s".
        /// </summary>
        public static string Speed(double bytesPerSecond)
        {
            if (double.IsNaN(bytesPerSecond) || double.IsInfinity(bytesPerSecond) || bytesPerSecond <= 0d)
            {
                return "0 B/s";
            }

            return Bytes(bytesPerSecond) + "/s";
        }

        public static string Date(DateTime value)
        {
            return value.ToString("dd MMM yyyy", CultureInfo.CurrentCulture);
        }

        public static string Date(DateTime? value)
        {
            return value.HasValue ? Date(value.Value) : "Unknown";
        }

        public static string DateTimeOffset(DateTimeOffset value)
        {
            return value.ToLocalTime().ToString("dd MMM yyyy, HH:mm", CultureInfo.CurrentCulture);
        }
    }
}
