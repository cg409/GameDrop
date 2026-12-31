using System;
using System.Globalization;
using GameDrop.App.Infrastructure;

namespace GameDrop.App.Infrastructure
{
    public static class TorrentFormatting
    {
        public static string Rate(long bytesPerSecond)
        {
            return bytesPerSecond <= 0
                ? "0 B/s"
                : Formatters.Bytes(bytesPerSecond) + "/s";
        }

        public static string Eta(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            {
                return "—";
            }

            if (seconds < 1)
            {
                return "<1s";
            }

            if (seconds < 60)
            {
                return ((int)Math.Round(seconds)).ToString(CultureInfo.CurrentCulture) + "s";
            }

            if (seconds < 3600)
            {
                var minutes = (int)(seconds / 60);
                var remainder = (int)(seconds % 60);
                return remainder == 0
                    ? minutes + "m"
                    : minutes + "m " + remainder.ToString("00", CultureInfo.CurrentCulture) + "s";
            }

            if (seconds < 86400)
            {
                var hours = (int)(seconds / 3600);
                var minutes = (int)((seconds % 3600) / 60);
                return minutes == 0
                    ? hours + "h"
                    : hours + "h " + minutes.ToString("00", CultureInfo.CurrentCulture) + "m";
            }

            var days = (int)(seconds / 86400);
            var extraHours = (int)((seconds % 86400) / 3600);
            return extraHours == 0
                ? days + "d"
                : days + "d " + extraHours + "h";
        }
    }
}
