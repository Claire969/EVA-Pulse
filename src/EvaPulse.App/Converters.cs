using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using EvaPulse.Core.Models;
using EvaPulse.Presentation;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.App;

/// <summary>
/// The palette of the active theme, as frozen brushes, for code that draws or converts (charts, gauges, converters).
/// r5.3: no longer fixed — <see cref="Set"/> replaces it when a theme is applied (UI thread), and the applier refreshes
/// bindings and redraws, so converter results and custom drawings follow the theme. Names are the pre-r5.3 ones.
/// </summary>
public static class Palette
{
    private static Brushes _current = new(EvaPulse.Presentation.Themes.OfficialThemes.UpperDeck);

    /// <summary>Changes on every theme application (drawing caches compare it).</summary>
    public static int Version { get; private set; }

    public static SolidColorBrush Background => _current.Background;
    public static SolidColorBrush Panel => _current.Panel;
    public static SolidColorBrush Secondary => _current.Secondary;
    public static SolidColorBrush Border => _current.Border;
    public static SolidColorBrush Cyan => _current.Accent;
    public static SolidColorBrush Text => _current.Text;
    public static SolidColorBrush TextSecondary => _current.TextSecondary;
    public static SolidColorBrush Green => _current.Healthy;
    public static SolidColorBrush Purple => _current.Series3;
    public static SolidColorBrush Warning => _current.Warning;
    public static SolidColorBrush Error => _current.Error;

    /// <summary>Stale readings: muted, clearly not live.</summary>
    public static SolidColorBrush Stale => _current.Muted;

    public static SolidColorBrush Inset => _current.Inset;
    public static SolidColorBrush Band24 => _current.Band24;
    public static SolidColorBrush Series1 => _current.Series1;
    public static SolidColorBrush Series2 => _current.Series2;
    public static SolidColorBrush Series3 => _current.Series3;

    /// <summary>The accent colour itself (glows, halos).</summary>
    public static Color AccentColor => _current.Accent.Color;

    /// <summary>The more readable of white and the theme's dark ink on <paramref name="fill"/>.</summary>
    public static SolidColorBrush TextOn(SolidColorBrush fill)
    {
        ArgumentNullException.ThrowIfNull(fill);
        var c = fill.Color;
        var on = new EvaPulse.Presentation.Themes.ThemeColor(c.R, c.G, c.B);
        var white = new EvaPulse.Presentation.Themes.ThemeColor(255, 255, 255);
        var ink = new EvaPulse.Presentation.Themes.ThemeColor(0x0B, 0x16, 0x20);
        return EvaPulse.Presentation.Themes.ThemeColor.Contrast(white, on) >= EvaPulse.Presentation.Themes.ThemeColor.Contrast(ink, on) ? _current.White : _current.Ink;
    }

    /// <summary>Uses another theme's palette (UI thread; called by the theme applier).</summary>
    public static void Set(EvaPulse.Presentation.Themes.ThemeDefinition theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        _current = new Brushes(theme);
        Version++;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>A theme was applied (controls that draw in code redraw; subscribe while loaded only).</summary>
    public static event EventHandler? Changed;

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
        ProbeKind.Gateway => Series1,
        ProbeKind.Internet => Series2,
        _ => Series3,
    };

    /// <summary>A frozen brush of a theme colour.</summary>
    public static SolidColorBrush Make(EvaPulse.Presentation.Themes.ThemeColor c, double opacity = 1)
    {
        var brush = new SolidColorBrush(Color.FromArgb(c.A, c.R, c.G, c.B)) { Opacity = opacity };
        brush.Freeze();
        return brush;
    }

    private sealed class Brushes(EvaPulse.Presentation.Themes.ThemeDefinition theme)
    {
        public SolidColorBrush Background { get; } = Make(theme.Palette.Background);
        public SolidColorBrush Panel { get; } = Make(theme.CompositeSurface);
        public SolidColorBrush Secondary { get; } = Make(theme.Palette.Hover);
        public SolidColorBrush Border { get; } = Make(theme.Palette.Border);
        public SolidColorBrush Accent { get; } = Make(theme.Palette.Accent);
        public SolidColorBrush Text { get; } = Make(theme.Palette.Foreground);
        public SolidColorBrush TextSecondary { get; } = Make(theme.Palette.Secondary);
        public SolidColorBrush Healthy { get; } = Make(theme.Palette.Healthy);
        public SolidColorBrush Warning { get; } = Make(theme.Palette.Warning);
        public SolidColorBrush Error { get; } = Make(theme.Palette.Error);
        public SolidColorBrush Muted { get; } = Make(theme.Palette.Muted);
        public SolidColorBrush Inset { get; } = Make(theme.Palette.Inset);
        public SolidColorBrush Band24 { get; } = Make(theme.Palette.Band24);
        public SolidColorBrush Series1 { get; } = Make(theme.Palette.Series1);
        public SolidColorBrush Series2 { get; } = Make(theme.Palette.Series2);
        public SolidColorBrush Series3 { get; } = Make(theme.Palette.Series3);
        public SolidColorBrush White { get; } = Make(new EvaPulse.Presentation.Themes.ThemeColor(255, 255, 255));
        public SolidColorBrush Ink { get; } = Make(new EvaPulse.Presentation.Themes.ThemeColor(0x0B, 0x16, 0x20));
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
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var foreground = string.Equals(parameter as string, "Foreground", StringComparison.Ordinal);
        return value switch
        {
            WifiBandKind.Ghz2_4 => foreground ? Palette.TextOn(Palette.Band24) : Palette.Band24,
            WifiBandKind.Ghz5 => foreground ? Palette.TextOn(Palette.Cyan) : Palette.Cyan,
            WifiBandKind.Ghz6 => foreground ? Palette.TextOn(Palette.Purple) : Palette.Purple,
            _ => foreground ? Palette.TextSecondary : System.Windows.Media.Brushes.Transparent,
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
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

/// <summary>r5.3: "#RRGGBB" (a theme preview colour) → frozen brush; anything else → transparent.</summary>
public sealed class HexBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        EvaPulse.Presentation.Themes.ThemeColor.TryParse(value as string, out var c) ? Palette.Make(c) : System.Windows.Media.Brushes.Transparent;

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
