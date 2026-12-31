using System;
using System.Globalization;

namespace GameDrop.App.Infrastructure
{
    /// <summary>
    /// Pure time-window rules for scheduled downloads. While the master switch
    /// is off the schedule "doesn't care" and everything is allowed. When it is
    /// on, the user can set a daily start time, a stop time, both, or neither.
    /// Blank start means 00:00 for display; blank stop means 24:00 (no stop).
    /// </summary>
    public static class DownloadSchedule
    {
        public const int NightEndMinutes = 7 * 60;

        /// <summary>
        /// Returns true when a download is allowed to run at <paramref name="now"/>.
        /// Off or no bounds allows everything. Only a start time allows starts
        /// from that time until midnight. Only a stop time allows 00:00 until
        /// the stop time. With both, the window is [start, stop) on the same
        /// day or wraps overnight when start is later than stop. Equal start
        /// and stop means there is no time limit (open all day).
        /// </summary>
        public static bool IsAllowed(UserPreferencesService preferences, DateTimeOffset now)
        {
            if (preferences == null || !preferences.DownloadScheduleEnabled)
            {
                return true;
            }

            var start = preferences.DownloadStartMinutes;
            var stop = preferences.DownloadStopMinutes;
            if (!start.HasValue && !stop.HasValue)
            {
                return true;
            }

            var local = now.ToLocalTime();
            var seconds = local.Hour * 3600 + local.Minute * 60 + local.Second;

            if (start.HasValue && stop.HasValue)
            {
                var startSeconds = start.Value * 60;
                var stopSeconds = stop.Value * 60;
                if (startSeconds == stopSeconds)
                {
                    return true;
                }

                if (startSeconds < stopSeconds)
                {
                    return seconds >= startSeconds && seconds < stopSeconds;
                }

                // Overnight window: for example 22:00 - 07:00.
                return seconds >= startSeconds || seconds < stopSeconds;
            }

            if (start.HasValue)
            {
                return seconds >= start.Value * 60;
            }

            return seconds < stop.Value * 60;
        }

        /// <summary>
        /// Running transfers are auto-paused only when a stop time exists and
        /// the window is currently closed. With only a start time, already
        /// running transfers keep going past midnight; the start time gates
        /// new, resumed and restored transfers.
        /// </summary>
        public static bool ShouldPauseRunning(UserPreferencesService preferences, DateTimeOffset now)
        {
            return preferences != null
                && preferences.DownloadScheduleEnabled
                && preferences.DownloadStopMinutes.HasValue
                && !IsAllowed(preferences, now);
        }

        public static string FormatMinutes(int minutes)
        {
            if (minutes < 0)
            {
                minutes = 0;
            }
            else if (minutes > 1439)
            {
                minutes = 1439;
            }

            return (minutes / 60).ToString("00", CultureInfo.InvariantCulture)
                + ":" + (minutes % 60).ToString("00", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Window text with blanks shown explicitly: blank start is 00:00 and
        /// blank stop is 24:00.
        /// </summary>
        public static string FormatWindow(UserPreferencesService preferences)
        {
            var start = preferences == null ? null : preferences.DownloadStartMinutes;
            var stop = preferences == null ? null : preferences.DownloadStopMinutes;
            return (start.HasValue ? FormatMinutes(start.Value) : "00:00")
                + " \u2013 "
                + (stop.HasValue ? FormatMinutes(stop.Value) : "24:00");
        }

        /// <summary>
        /// Short badge for the settings navigation and card header.
        /// </summary>
        public static string FormatBadge(UserPreferencesService preferences)
        {
            if (preferences == null || !preferences.DownloadScheduleEnabled)
            {
                return "Off";
            }

            var start = preferences.DownloadStartMinutes;
            var stop = preferences.DownloadStopMinutes;
            if (!start.HasValue && !stop.HasValue)
            {
                return "Any time";
            }

            if (start.HasValue && stop.HasValue)
            {
                return start.Value == stop.Value
                    ? "All day"
                    : FormatMinutes(start.Value) + " \u2013 " + FormatMinutes(stop.Value);
            }

            return start.HasValue
                ? "From " + FormatMinutes(start.Value)
                : "Until " + FormatMinutes(stop.Value);
        }

        /// <summary>
        /// Parses a 24-hour time. Accepts H:mm and HH:mm only.
        /// </summary>
        public static bool TryParseTime(string text, out int minutes)
        {
            minutes = 0;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            var parts = text.Trim().Split(':');
            if (parts.Length != 2
                || parts[0].Length < 1
                || parts[0].Length > 2
                || parts[1].Length != 2)
            {
                return false;
            }

            int hour;
            int minute;
            if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out hour)
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minute))
            {
                return false;
            }

            if (hour < 0 || hour > 23 || minute < 0 || minute > 59)
            {
                return false;
            }

            minutes = hour * 60 + minute;
            return true;
        }

        /// <summary>
        /// Short reason shown on a transfer that is waiting for the schedule.
        /// Returns null when the schedule is off or has no time limits.
        /// </summary>
        public static string DescribeWaiting(UserPreferencesService preferences)
        {
            if (preferences == null || !preferences.DownloadScheduleEnabled)
            {
                return null;
            }

            var start = preferences.DownloadStartMinutes;
            var stop = preferences.DownloadStopMinutes;
            if (!start.HasValue && !stop.HasValue)
            {
                return null;
            }

            if (start.HasValue && stop.HasValue && start.Value == stop.Value)
            {
                // Equal start and stop keeps the window open all day, so no
                // transfer is ever parked waiting for it.
                return null;
            }

            return "Waiting for the download window (" + FormatWindow(preferences) + ")";
        }

        /// <summary>
        /// Full description of the selected rule for the Settings page.
        /// </summary>
        public static string DescribeRule(UserPreferencesService preferences)
        {
            if (preferences == null || !preferences.DownloadScheduleEnabled)
            {
                return "Schedule is off. New downloads start as soon as you add them.";
            }

            var start = preferences.DownloadStartMinutes;
            var stop = preferences.DownloadStopMinutes;
            if (!start.HasValue && !stop.HasValue)
            {
                return "No start or stop time is set, so downloads can run any time. Add a start time, a stop time, or both to limit them.";
            }

            if (start.HasValue && stop.HasValue)
            {
                if (start.Value == stop.Value)
                {
                    return "Start and stop are both " + FormatMinutes(start.Value)
                        + " each day, so the window stays open all day and downloads can run any time.";
                }

                var startText = FormatMinutes(start.Value);
                var stopText = FormatMinutes(stop.Value);
                if (start.Value < stop.Value)
                {
                    return "Downloads can run from " + startText + " to " + stopText
                        + " each day. New downloads wait outside that window, and running transfers pause at "
                        + stopText + " until it opens again at " + startText + ".";
                }

                return "Downloads can run overnight from " + startText + " to " + stopText
                    + " each day. New downloads wait outside that window, and running transfers pause at "
                    + stopText + " until it opens again at " + startText + ".";
            }

            if (start.HasValue)
            {
                return "Downloads can start from " + FormatMinutes(start.Value)
                    + " onward each day. With no stop time, running transfers keep going past midnight.";
            }

            return "Downloads can run from 00:00 until " + FormatMinutes(stop.Value)
                + " each day. Running transfers pause at " + FormatMinutes(stop.Value)
                + " and continue when the window opens again at 00:00.";
        }

        /// <summary>
        /// One-line status for the Settings page at the given moment.
        /// </summary>
        public static string DescribeStatus(UserPreferencesService preferences, DateTimeOffset now)
        {
            if (preferences == null || !preferences.DownloadScheduleEnabled)
            {
                return "Schedule is off. Downloads are allowed right now.";
            }

            var start = preferences.DownloadStartMinutes;
            var stop = preferences.DownloadStopMinutes;
            if (!start.HasValue && !stop.HasValue)
            {
                return "No time limits are set. Downloads are allowed any time.";
            }

            if (start.HasValue && stop.HasValue && start.Value == stop.Value)
            {
                return "Start and stop are the same, so the window is open all day. Downloads are allowed any time.";
            }

            if (IsAllowed(preferences, now))
            {
                return stop.HasValue
                    ? "The download window is open now (until " + FormatMinutes(stop.Value) + ")."
                    : "The download window is open now (until midnight).";
            }

            var startMinute = start.HasValue ? start.Value : 0;
            var opensToday = OpensLaterToday(now, startMinute);
            var opens = "It opens again " + (opensToday ? "today" : "tomorrow")
                + " at " + FormatMinutes(startMinute) + ".";

            if (!stop.HasValue)
            {
                return "Before the start time. New downloads and resumes wait; running transfers keep going. " + opens;
            }

            return "Outside the download window. New downloads wait and running transfers pause. " + opens;
        }

        private static bool OpensLaterToday(DateTimeOffset now, int startMinute)
        {
            var local = now.ToLocalTime();
            var seconds = local.Hour * 3600 + local.Minute * 60 + local.Second;
            return seconds < startMinute * 60;
        }
    }
}
