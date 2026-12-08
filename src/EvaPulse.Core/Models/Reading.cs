namespace EvaPulse.Core.Models;

/// <summary>How a displayed value was obtained.</summary>
public enum ReadingSource
{
    /// <summary>The value is not available. Nothing may be displayed as a measurement.</summary>
    Unavailable,

    /// <summary>Measured or reported directly by the OS / network.</summary>
    Measured,

    /// <summary>Derived from another value (e.g. dBm estimated from signal quality). Must be labelled as an estimate.</summary>
    Estimated,

    /// <summary>Value entered or configured by the user (e.g. a target override).</summary>
    Configured,

    /// <summary>Produced by a simulator. Must never be presented as a measurement.</summary>
    Simulated,
}

/// <summary>
/// A value together with its provenance, so the UI can never present an estimated
/// or simulated value as a genuine measurement.
/// </summary>
public readonly record struct Reading<T>
{
    private Reading(T? value, ReadingSource source, string? note)
    {
        Value = value;
        Source = source;
        Note = note;
    }

    public T? Value { get; }

    public ReadingSource Source { get; }

    /// <summary>Optional explanation, e.g. why a value is unavailable.</summary>
    public string? Note { get; }

    public bool HasValue => Source != ReadingSource.Unavailable;

    public bool IsGenuineMeasurement => Source == ReadingSource.Measured;

    public static Reading<T> Measured(T value) => new(value, ReadingSource.Measured, null);

    public static Reading<T> Estimated(T value, string note)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(note);
        return new(value, ReadingSource.Estimated, note);
    }

    public static Reading<T> Configured(T value) => new(value, ReadingSource.Configured, null);

    public static Reading<T> Simulated(T value) => new(value, ReadingSource.Simulated, "Simulated value");

    public static Reading<T> Unavailable(string? reason = null) => new(default, ReadingSource.Unavailable, reason);
}
