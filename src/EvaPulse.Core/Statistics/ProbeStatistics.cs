using EvaPulse.Core.Models;

namespace EvaPulse.Core.Statistics;

/// <summary>
/// Latency figures, computed only from genuine target responses (see
/// <see cref="ProbeOutcomeExtensions.IsTargetResponse"/>). Timeouts never contribute.
/// </summary>
/// <param name="SampleCount">Number of response-time samples.</param>
/// <param name="MinimumMs">Lowest response time.</param>
/// <param name="AverageMs">Arithmetic mean response time.</param>
/// <param name="MaximumMs">Highest response time.</param>
/// <param name="JitterMs">
/// Mean absolute difference between consecutive response-time samples, in send order.
/// Null when fewer than two samples exist.
/// </param>
/// <param name="JitterPairCount">Number of consecutive pairs used for jitter.</param>
public sealed record LatencySummary(
    long SampleCount,
    double MinimumMs,
    double AverageMs,
    double MaximumMs,
    double? JitterMs,
    long JitterPairCount);

/// <summary>Counters and latency for either the whole session or the rolling window.</summary>
public sealed record ProbeStatistics
{
    public static readonly ProbeStatistics Empty = new();

    /// <summary>Requests with a final outcome (cancelled and pending requests excluded).</summary>
    public long Completed { get; init; }

    /// <summary>ICMP: echo replies. DNS: names resolved (NOERROR).</summary>
    public long Succeeded { get; init; }

    /// <summary>Completed requests that did not succeed. ICMP: packet loss. DNS: query failures.</summary>
    public long Failed { get; init; }

    /// <summary>
    /// Requests the target answered (ICMP echo reply; any DNS response including NXDOMAIN/SERVFAIL/REFUSED).
    /// For DNS this measures server responsiveness separately from resolution success.
    /// </summary>
    public long TargetResponses { get; init; }

    /// <summary>Completed requests that received no answer from the target (timeouts, ICMP errors, local errors).</summary>
    public long NoResponse => Completed - TargetResponses;

    /// <summary>
    /// Requests that could not even be sent (no route, socket error, adapter down) — a problem on
    /// this computer, <b>not</b> packet loss on the network. Included in <see cref="Failed"/>.
    /// </summary>
    public long LocalErrors { get; init; }

    /// <summary>Requests that actually went out on the network (completed minus local errors).</summary>
    public long NetworkAttempts => Completed - LocalErrors;

    /// <summary>
    /// Failures on the network only (packet loss for ICMP, query failures for DNS):
    /// (Failed − LocalErrors) / NetworkAttempts × 100. Null when nothing went out.
    /// Used by the diagnostic "degraded" rule.
    /// </summary>
    public double? NetworkFailurePercent => NetworkAttempts == 0 ? null : (Failed - LocalErrors) * 100.0 / NetworkAttempts;

    /// <summary>Failed / Completed × 100, local errors included. Null when nothing has completed.</summary>
    public double? FailurePercent => Completed == 0 ? null : Failed * 100.0 / Completed;

    /// <summary>NoResponse / Completed × 100. Null when nothing has completed.</summary>
    public double? NoResponsePercent => Completed == 0 ? null : NoResponse * 100.0 / Completed;

    /// <summary>Null when no response time has been measured.</summary>
    public LatencySummary? Latency { get; init; }
}
