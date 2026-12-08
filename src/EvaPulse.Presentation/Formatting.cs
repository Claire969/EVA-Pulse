using System.Globalization;
using EvaPulse.Core.Models;

namespace EvaPulse.Presentation;

/// <summary>Visual meaning of a value; the view maps it to a colour from the approved palette.</summary>
public enum StatusKind
{
    /// <summary>Secondary text (#A8BACB): neutral, idle, disabled.</summary>
    Neutral,

    /// <summary>Cyan (#55CBD8) / green (#71D9A0): working.</summary>
    Good,

    /// <summary>Amber (#E8B45E): degraded, estimated, needs attention.</summary>
    Warning,

    /// <summary>Red (#F17D7D): failing.</summary>
    Error,

    /// <summary>Grey, dated: not live anymore.</summary>
    Stale,

    /// <summary>Cyan, informational: collecting data.</summary>
    Info,
}

/// <summary>A displayed value with its provenance (never shows an estimate as a measurement).</summary>
/// <param name="Text">Text to show ("—" when unavailable).</param>
/// <param name="Kind">Measured, Estimated, Configured, Simulated or Unavailable.</param>
/// <param name="Note">Tooltip: why unavailable, or how it was estimated.</param>
public sealed record ReadingView(string Text, ReadingSource Kind, string? Note)
{
    public bool IsEstimated => Kind == ReadingSource.Estimated;

    public bool IsUnavailable => Kind == ReadingSource.Unavailable;

    /// <summary>Suffix shown after estimated or simulated values.</summary>
    public string Badge => Kind switch
    {
        ReadingSource.Estimated => "estimated",
        ReadingSource.Simulated => "simulated",
        _ => string.Empty,
    };
}

/// <summary>Formatting rules shared by every view. English, invariant culture.</summary>
public static class Format
{
    public const string None = "—";

    private static readonly CultureInfo C = CultureInfo.InvariantCulture;

    /// <summary>Latency: "&lt;1 ms" under one millisecond, otherwise whole milliseconds (one decimal below 10 ms).</summary>
    public static string Latency(double? ms) => ms switch
    {
        null => None,
        < 1 => "<1 ms",
        < 10 => ms.Value.ToString("0.0", C) + " ms",
        _ => ms.Value.ToString("0", C) + " ms",
    };

    public static string Latency(TimeSpan? value) => Latency(value?.TotalMilliseconds);

    public static string Percent(double? value) => value is { } v ? v.ToString(v < 10 ? "0.0" : "0", C) + " %" : None;

    public static string Count(long value) => value.ToString("N0", C);

    public static string Duration(TimeSpan value) => value.TotalHours >= 1
        ? $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}"
        : $"{value.Minutes:00}:{value.Seconds:00}";

    public static string Rate(double? mbps) => mbps is { } v ? v.ToString("0", C) + " Mbit/s" : None;

    public static string LinkSpeed(long? bitsPerSecond) => bitsPerSecond switch
    {
        null => None,
        >= 1_000_000_000 => (bitsPerSecond.Value / 1_000_000_000.0).ToString("0.#", C) + " Gbit/s",
        _ => (bitsPerSecond.Value / 1_000_000.0).ToString("0", C) + " Mbit/s",
    };

    public static string LocalTime(DateTimeOffset utc) => utc.ToLocalTime().ToString("HH:mm:ss", C);

    public static ReadingView ReadingOf<T>(Reading<T> reading, Func<T, string> format)
    {
        ArgumentNullException.ThrowIfNull(format);
        return reading.HasValue && reading.Value is { } value
            ? new ReadingView(format(value), reading.Source, reading.Note)
            : new ReadingView(None, ReadingSource.Unavailable, reading.Note ?? "Not available");
    }
}
