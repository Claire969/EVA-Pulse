using System.Diagnostics;

namespace EvaPulse.Core.Abstractions;

/// <summary>
/// Clock used for scheduling and latency measurement.
/// </summary>
/// <remarks>
/// <see cref="Elapsed"/> is monotonic: it never goes backwards and is unaffected by
/// wall-clock changes (NTP, DST, manual changes). <see cref="UtcNow"/> is only for
/// displaying timestamps.
/// </remarks>
public interface IMonotonicClock
{
    /// <summary>Monotonic time elapsed since the clock origin.</summary>
    TimeSpan Elapsed { get; }

    /// <summary>Wall-clock time, for display only.</summary>
    DateTimeOffset UtcNow { get; }
}

/// <summary>Monotonic clock backed by a <see cref="TimeProvider"/> (the same source the engine uses for its timers).</summary>
public sealed class TimeProviderMonotonicClock : IMonotonicClock
{
    private readonly TimeProvider _timeProvider;
    private readonly long _origin;

    public TimeProviderMonotonicClock(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        _origin = timeProvider.GetTimestamp();
    }

    public TimeSpan Elapsed => _timeProvider.GetElapsedTime(_origin);

    public DateTimeOffset UtcNow => _timeProvider.GetUtcNow();
}

/// <summary>Production clock backed by <see cref="Stopwatch"/> (QueryPerformanceCounter on Windows).</summary>
public sealed class SystemMonotonicClock : IMonotonicClock
{
    private readonly long _origin = Stopwatch.GetTimestamp();

    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_origin);

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
