namespace EvaPulse.Core.Statistics;

/// <summary>Sizing and windowing options for one <see cref="StatisticsEngine"/>.</summary>
public sealed record StatisticsOptions
{
    /// <summary>Extra slots added on top of the computed sample capacity.</summary>
    public const int CapacityMargin = 64;

    /// <summary>Hard upper bound on retained samples per probe, whatever the settings.</summary>
    public const int MaximumSampleCapacity = 100_000;

    /// <summary>Duration of the rolling statistics window (by send time).</summary>
    public TimeSpan RollingWindow { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Number of finalized samples retained in memory (bounded RingBuffer).
    /// Session statistics do not depend on it: they are cumulative.
    /// </summary>
    public int SampleCapacity { get; init; } = 9_000 + CapacityMargin;

    /// <summary>
    /// Maximum number of requests that may be in flight or waiting for an earlier request
    /// to complete. Further sends are refused and counted as skipped, never queued.
    /// </summary>
    public int MaxOutstandingRequests { get; init; } = 32;

    /// <summary>
    /// Builds options able to hold <paramref name="retainedHistory"/> of samples at
    /// <paramref name="interval"/>, with an in-flight limit derived from the timeout.
    /// </summary>
    public static StatisticsOptions For(TimeSpan interval, TimeSpan timeout, TimeSpan rollingWindow, TimeSpan retainedHistory)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(rollingWindow, TimeSpan.Zero);

        var history = retainedHistory > rollingWindow ? retainedHistory : rollingWindow;
        var samples = (long)Math.Ceiling(history.Ticks / (double)interval.Ticks) + CapacityMargin;

        // Requests overlap when the timeout exceeds the interval: at 100 ms / 1000 ms up to
        // 10 can be in flight. Allow that plus headroom for completions that arrive out of order.
        var overlap = (int)Math.Ceiling(timeout.Ticks / (double)interval.Ticks);
        var maxOutstanding = Math.Clamp((overlap * 2) + 2, 4, 256);

        return new StatisticsOptions
        {
            RollingWindow = rollingWindow,
            SampleCapacity = (int)Math.Min(samples, MaximumSampleCapacity),
            MaxOutstandingRequests = maxOutstanding,
        };
    }

    public void Validate()
    {
        if (RollingWindow <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(RollingWindow), RollingWindow, "Must be positive.");
        }

        if (SampleCapacity <= 0 || SampleCapacity > MaximumSampleCapacity)
        {
            throw new ArgumentOutOfRangeException(nameof(SampleCapacity), SampleCapacity, $"Must be 1..{MaximumSampleCapacity}.");
        }

        if (MaxOutstandingRequests <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxOutstandingRequests), MaxOutstandingRequests, "Must be positive.");
        }
    }
}
