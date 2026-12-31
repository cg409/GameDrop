using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace GameDrop.App.Infrastructure
{
    public sealed class BytesConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is ulong)
            {
                return Formatters.Bytes((ulong)value);
            }

            if (value is long)
            {
                return Formatters.Bytes((long)value);
            }

            if (value is int)
            {
                return Formatters.Bytes((int)value);
            }

            if (value is double)
            {
                return Formatters.Bytes((double)value);
            }

            return "—";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }

    public sealed class DateConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is DateTime)
            {
                return Formatters.Date((DateTime)value);
            }

            if (value is DateTimeOffset)
            {
                return Formatters.DateTimeOffset((DateTimeOffset)value);
            }

            return "Unknown";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }

    public sealed class NotificationKindToneConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (!(value is NotificationKind))
            {
                return StatusTone.Info;
            }

            switch ((NotificationKind)value)
            {
                case NotificationKind.Success:
                    return StatusTone.Good;
                case NotificationKind.Warning:
                    return StatusTone.Warning;
                case NotificationKind.Error:
                    return StatusTone.Danger;
                default:
                    return StatusTone.Info;
            }
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }

    public sealed class ToneBrushConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var tone = value is StatusTone ? (StatusTone)value : StatusTone.Neutral;
            string key;
            switch (tone)
            {
                case StatusTone.Good:
                    key = "SuccessBrush";
                    break;
                case StatusTone.Info:
                    key = "InfoBrush";
                    break;
                case StatusTone.Warning:
                    key = "WarningBrush";
                    break;
                case StatusTone.Danger:
                    key = "DangerBrush";
                    break;
                default:
                    key = "TextMutedBrush";
                    break;
            }

            return Application.Current.TryFindResource(key) as Brush ?? Brushes.Gray;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }

    public sealed class ToneSurfaceConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var tone = value is StatusTone ? (StatusTone)value : StatusTone.Neutral;
            string key;
            switch (tone)
            {
                case StatusTone.Good:
                    key = "SuccessSurfaceBrush";
                    break;
                case StatusTone.Info:
                    key = "InfoSurfaceBrush";
                    break;
                case StatusTone.Warning:
                    key = "WarningSurfaceBrush";
                    break;
                case StatusTone.Danger:
                    key = "DangerSurfaceBrush";
                    break;
                default:
                    key = "NeutralSurfaceBrush";
                    break;
            }

            return Application.Current.TryFindResource(key) as Brush ?? Brushes.Transparent;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }

    public sealed class InverseBoolToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var flag = value is bool && (bool)value;
            return flag ? Visibility.Collapsed : Visibility.Visible;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }

    public sealed class InverseBoolConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return !(value is bool && (bool)value);
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return !(value is bool && (bool)value);
        }
    }

    public sealed class StringToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }

    public sealed class EmptyStringToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return string.IsNullOrWhiteSpace(value as string) ? Visibility.Visible : Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }

    public sealed class LabelCaseConverter : IValueConverter
    {
        // Renders ALL-CAPS view-model labels (used by the transfer details)
        // in normal sentence case without changing the tested view-model
        // strings themselves.
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var text = value as string;
            if (string.IsNullOrEmpty(text))
            {
                return text;
            }

            var hasLower = false;
            var hasUpper = false;
            foreach (var ch in text)
            {
                if (char.IsUpper(ch))
                {
                    hasUpper = true;
                }
                else if (char.IsLower(ch))
                {
                    hasLower = true;
                }
            }

            if (!hasUpper || hasLower)
            {
                return text;
            }

            var lower = text.ToLowerInvariant();
            return char.ToUpperInvariant(lower[0]) + lower.Substring(1);
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }

    public sealed class PercentTextConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is double)
            {
                return Formatters.Percent((double)value);
            }

            if (value is int)
            {
                return Formatters.Percent((int)value);
            }

            return "—";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }
}
