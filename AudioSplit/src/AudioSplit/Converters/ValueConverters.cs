using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using NAudio.CoreAudioApi.Interfaces;
using AudioSplit.Models;

namespace AudioSplit.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is Visibility.Visible;
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is not Visibility.Visible;
}

public sealed class PositiveIntToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is int count && count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class ZeroIntToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is int count && count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is not true;
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool hasValue = value is not null && (value is not string s || !string.IsNullOrWhiteSpace(s));
        bool invert = parameter is string p && p.Equals("invert", StringComparison.OrdinalIgnoreCase);
        return (hasValue ^ invert) ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class VolumeToPercentConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        float vol = value switch
        {
            float f => f,
            double d => (float)d,
            _ => 0f
        };
        return $"{Math.Round(vol * 100):0}%";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class PeakToWidthConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not float peak || values[1] is not double maxWidth)
            return 0d;

        double clamped = Math.Clamp(peak, 0f, 1f);
        return clamped * Math.Max(0d, maxWidth);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class PeakToHeightConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not float peak || values[1] is not double maxHeight)
            return 0d;

        double clamped = Math.Clamp(peak, 0f, 1f);
        return clamped * Math.Max(0d, maxHeight);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class DbToLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        float db = value switch
        {
            float f => f,
            double d => (float)d,
            _ => 0f
        };
        if (MathF.Abs(db) < 0.05f) return "0 dB";
        return db > 0 ? $"+{db:0.#} dB" : $"{db:0.#} dB";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class BalanceToLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        float bal = value switch
        {
            float f => f,
            double d => (float)d,
            _ => 0f
        };
        if (MathF.Abs(bal) < 0.02f) return "C";
        int pct = (int)Math.Round(MathF.Abs(bal) * 100f);
        return bal < 0 ? $"L {pct}%" : $"R {pct}%";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class PeakToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush NormalBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)));
    private static readonly SolidColorBrush HotBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)));
    private static readonly SolidColorBrush ClipBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        float peak = value is float f ? f : 0f;
        if (peak >= 0.90f) return ClipBrush;
        if (peak >= 0.72f) return HotBrush;
        return NormalBrush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}

public sealed class RouteStatusToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush ActiveBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)));
    private static readonly SolidColorBrush StoppedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x6E, 0x68, 0x6C)));
    private static readonly SolidColorBrush WarningBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)));
    private static readonly SolidColorBrush ErrorBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is RouteStatus status
            ? status switch
            {
                RouteStatus.Active => ActiveBrush,
                RouteStatus.FeedbackBlocked => WarningBrush,
                RouteStatus.Disconnected => WarningBrush,
                RouteStatus.Error => ErrorBrush,
                _ => StoppedBrush
            }
            : StoppedBrush;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}

public sealed class RouteStatusToTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is RouteStatus status
            ? status switch
            {
                RouteStatus.Active => "Active",
                RouteStatus.Stopped => "Stopped",
                RouteStatus.Disconnected => "Device Lost",
                RouteStatus.FeedbackBlocked => "Feedback Guard",
                RouteStatus.Error => "Error",
                _ => "Idle"
            }
            : "Idle";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class MuteToLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? "Muted" : "Mute";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class SessionStateToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush ActiveBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)));
    private static readonly SolidColorBrush InactiveBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x6E, 0x68, 0x6C)));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is AudioSessionState.AudioSessionStateActive ? ActiveBrush : InactiveBrush;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}

public sealed class SessionStateToTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is AudioSessionState state
            ? state switch
            {
                AudioSessionState.AudioSessionStateActive => "Playing",
                AudioSessionState.AudioSessionStateInactive => "Idle",
                AudioSessionState.AudioSessionStateExpired => "Expired",
                _ => "Idle"
            }
            : "Idle";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
