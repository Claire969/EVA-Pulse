using EvaPulse.Core.Models;

namespace EvaPulse.Core.Statistics;

/// <summary>
/// Compact, immutable sample stored in the bounded buffer once a result has been
/// applied in send order.
/// </summary>
public readonly record struct FinalizedSample(
    long SequenceNumber,
    TimeSpan SentAt,
    ProbeOutcome Outcome,
    TimeSpan? RoundTripTime)
{
    /// <summary>True when this sample carries a genuine response time.</summary>
    public bool HasLatency => RoundTripTime.HasValue;

    public static FinalizedSample From(ProbeResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new FinalizedSample(result.SequenceNumber, result.SentAt, result.Outcome, result.RoundTripTime);
    }
}
