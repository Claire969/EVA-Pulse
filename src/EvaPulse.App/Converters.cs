using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using EvaPulse.Core.Models;
using EvaPulse.Presentation;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.App;

/// <summary>The approved EVA Pulse palette, as frozen brushes.</summary>
public static class Palette
{
    public static readonly SolidColorBrush Background = Make(0x10, 0x18, 0x20);
    public static readonly SolidColorBrush Panel = Make(0x1B, 0x27, 0x33);
    public static readonly SolidColorBrush Secondary = Make(0x27, 0x36, 0x45);
    public static readonly SolidColorBrush Border = Make(0x34, 0x44, 0x54);
    public static readonly SolidColorBrush Cyan = Make(0x55, 0xCB, 0xD8);
    public static readonly SolidColorBrush Text = Make(0xF3, 0xF7, 0xFA);
    public static readonly SolidColorBrush TextSecondary = Make(0xA8, 0xBA, 0xCB);
    public static readonly SolidColorBrush Green = Make(0x71, 0xD9, 0xA0);
    public static readonly SolidColorBrush Purple = Make(0xC0, 0xA5, 0xEF);
    public static readonly SolidColorBrush Warning = Make(0xE8, 0xB4, 0x5E);
    public static readonly SolidColorBrush Error = Make(0xF1, 0x7D, 0x7D);

    /// <summary>Stale readings: grey, clearly not live.</summary>
    public static readonly SolidColorBrush Stale = Make(0x6B, 0x7C, 0x8C);

    public static SolidColorBrush For(StatusKind kind) => kind switch
    {
        StatusKind.Good => Green,
        StatusKind.Warning => Warning,
        StatusKind.Error => Error,
        StatusKind.Stale => Stale,
        StatusKind.Info => Cyan,
        _ => TextSecondary,
    };

    public static SolidColorBrush For(ProbeKind kind) => kind switch
    {
        ProbeKind.Gateway => Cyan,
        ProbeKind.Internet => Green,
        _ => Purple,
    };

    private static SolidColorBrush Make(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

/// <summary>StatusKind → brush.</summary>
public sealed class StatusBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is StatusKind kind ? Palette.For(kind) : Palette.TextSecondary;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>ProbeKind → series colour (Gateway cyan, Internet green, DNS purple).</summary>
public sealed class ProbeBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is ProbeKind kind ? Palette.For(kind) : Palette.Cyan;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Reading provenance → value brush: unavailable grey, estimated amber, measured white.</summary>
public sealed class ReadingBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        ReadingSource.Unavailable => Palette.Stale,
        ReadingSource.Estimated or ReadingSource.Simulated => Palette.Warning,
        _ => Palette.Text,
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>null / empty string / false → Collapsed; anything else → Visible. "Invert" parameter reverses.</summary>
public sealed class VisibleWhenConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var visible = value switch
        {
            null => false,
            bool b => b,
            string s => !string.IsNullOrWhiteSpace(s),
            int n => n > 0,
            _ => true,
        };
        if (parameter is string p && p == "Invert")
        {
            visible = !visible;
        }

        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Phase 6.4.1: Visible when an enum value's name equals the converter parameter.</summary>
public sealed class EnumVisibleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not null && parameter is string name && string.Equals(value.ToString(), name, StringComparison.Ordinal)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>History TimeSpan → "30 s", "1 min", "5 min", "15 min".</summary>
public sealed class HistoryLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        TimeSpan t when t.TotalSeconds < 60 => $"{t.TotalSeconds:0} s",
        TimeSpan t => $"{t.TotalMinutes:0} min",
        int seconds when seconds < 60 => $"{seconds} s",
        int seconds => $"{seconds / 60} min",
        _ => string.Empty,
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>SignalLevel → brush: green good, amber fair, red poor, grey none (signal strength only).</summary>
/// <summary>
/// Band badge colours: 2.4 GHz slate, 5 GHz cyan, 6 GHz purple. Chosen to stay apart from the signal colours
/// (green / amber / red) — they identify the band, they do not grade it. Parameter "Foreground" gives the text colour.
/// </summary>
public sealed class BandBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush Slate = Freeze(new SolidColorBrush(Color.FromRgb(0x5B, 0x6E, 0x82)));
    private static readonly SolidColorBrush DarkText = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x18, 0x20)));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var foreground = string.Equals(parameter as string, "Foreground", StringComparison.Ordinal);
        return value switch
        {
            WifiBandKind.Ghz2_4 => foreground ? Palette.Text : Slate,
            WifiBandKind.Ghz5 => foreground ? DarkText : Palette.Cyan,
            WifiBandKind.Ghz6 => foreground ? DarkText : Palette.Purple,
            _ => foreground ? Palette.TextSecondary : Brushes.Transparent,
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}

/// <summary>Short band label for the badge ("2.4 GHz", "5 GHz", "6 GHz"; empty when unknown).</summary>
public sealed class BandTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        WifiBandKind.Ghz2_4 => "2.4 GHz",
        WifiBandKind.Ghz5 => "5 GHz",
        WifiBandKind.Ghz6 => "6 GHz",
        _ => string.Empty,
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Visible when a band is known.</summary>
public sealed class BandVisibleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is WifiBandKind kind && kind != WifiBandKind.None ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>IP instance connection dot: grey stopped, cyan collecting, green reachable, amber degraded, red unreachable.</summary>
public sealed class PingDotBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        EvaPulse.Presentation.IpConfig.PingDot.Collecting => Palette.Cyan,
        EvaPulse.Presentation.IpConfig.PingDot.Reachable => Palette.Green,
        EvaPulse.Presentation.IpConfig.PingDot.Degraded => Palette.Warning,
        EvaPulse.Presentation.IpConfig.PingDot.Unreachable => Palette.Error,
        _ => Palette.Stale,
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Link state colour for the IP instance status line.</summary>
public sealed class LinkBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        EvaPulse.Core.Ipv4.LinkState.Up => Palette.Green,
        EvaPulse.Core.Ipv4.LinkState.Down or EvaPulse.Core.Ipv4.LinkState.Missing => Palette.Error,
        _ => Palette.Stale,
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class SignalBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        SignalLevel.Good => Palette.Green,
        SignalLevel.Fair => Palette.Warning,
        SignalLevel.Poor => Palette.Error,
        _ => Palette.Stale,
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Phase 6.2.2-a3: icon resource key ("Icon.Ethernet"…) → the shared geometry; unknown keys → the generic network icon.</summary>
public sealed class IconGeometryConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        (value is string key ? Application.Current?.TryFindResource(key) as System.Windows.Media.Geometry : null)
        ?? Application.Current?.TryFindResource("Icon.Network");

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
