using EvaPulse.Core.Models;

namespace EvaPulse.Core.Statistics;

/// <summary>Immutable point-in-time view of one probe's statistics.</summary>
public sealed record StatisticsSnapshot
{
    public required MonitoringContext Context { get; init; }

    /// <summary>Monotonic time when this context's statistics started.</summary>
    public required TimeSpan StartedAt { get; init; }

    /// <summary>Monotonic time when the snapshot was taken.</summary>
    public required TimeSpan TakenAt { get; init; }

    public TimeSpan Duration => TakenAt - StartedAt;

    /// <summary>Cumulative statistics since the context started. Independent of sample retention.</summary>
    public required ProbeStatistics Session { get; init; }

    /// <summary>Statistics over requests sent during the last <see cref="RollingWindow"/>.</summary>
    public required ProbeStatistics Rolling { get; init; }

    public required TimeSpan RollingWindow { get; init; }

    /// <summary>
    /// True when retained samples no longer cover the whole rolling window
    /// (the window is larger than the bounded buffer). Rolling figures then cover less time.
    /// </summary>
    public required bool RollingWindowTruncated { get; init; }

    /// <summary>Requests registered as sent (completed + cancelled + in flight + awaiting ordering).</summary>
    public required long Sent { get; init; }

    /// <summary>Requests still in flight. Never counted as failures.</summary>
    public required int Pending { get; init; }

    /// <summary>
    /// Results already received but held back until earlier requests complete,
    /// so statistics are always applied in send order.
    /// </summary>
    public required int AwaitingOrdering { get; init; }

    /// <summary>Cancelled requests. Never counted as sent attempts, failures or loss.</summary>
    public required long Cancelled { get; init; }

    /// <summary>Send slots skipped because the in-flight limit was reached. Not loss.</summary>
    public required long Skipped { get; init; }

    /// <summary>Results rejected: another context, unknown or duplicate sequence number.</summary>
    public required long Rejected { get; init; }

    /// <summary>Most recent completed request (highest sequence number), as soon as it arrives.</summary>
    public required ProbeResult? Latest { get; init; }

    /// <summary>Trailing run of failed requests, in send order.</summary>
    public required int ConsecutiveFailures { get; init; }

    /// <summary>Trailing run of requests without any answer from the target, in send order.</summary>
    public required int ConsecutiveNoResponse { get; init; }

    /// <summary>Trailing run of local errors (requests that could not be sent), in send order.</summary>
    public required int ConsecutiveLocalErrors { get; init; }

    /// <summary>At least one sample came from a simulator. The UI must label the data as simulated.</summary>
    public required bool ContainsSimulatedSamples { get; init; }
}
