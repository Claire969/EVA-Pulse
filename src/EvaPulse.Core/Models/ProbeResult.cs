namespace EvaPulse.Core.Models;

/// <summary>Where a sample comes from.</summary>
public enum SampleOrigin
{
    /// <summary>Genuine measurement on the network.</summary>
    Network,

    /// <summary>Produced by a simulated probe (tests, demos). Must never be shown as a real measurement.</summary>
    Simulated,
}

/// <summary>
/// Final result of one probe request.
/// </summary>
/// <remarks>
/// Timestamps come from a monotonic clock (<see cref="Abstractions.IMonotonicClock"/>) and are
/// expressed as the time elapsed since the clock origin. <see cref="SentAtUtc"/> is wall-clock
/// time, for display and logs only — never for interval or latency arithmetic.
/// </remarks>
public sealed record ProbeResult
{
    public ProbeResult(
        Guid contextId,
        long sequenceNumber,
        TimeSpan sentAt,
        TimeSpan completedAt,
        DateTimeOffset sentAtUtc,
        ProbeOutcome outcome,
        TimeSpan? roundTripTime,
        SampleOrigin origin = SampleOrigin.Network,
        int? dnsResponseCode = null,
        bool dnsUsedTcp = false)
    {
        if (sequenceNumber <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sequenceNumber), "Sequence numbers start at 1.");
        }

        if (roundTripTime is { } rtt)
        {
            if (rtt < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(roundTripTime), "Round-trip time cannot be negative.");
            }

            if (!outcome.IsTargetResponse())
            {
                // A timeout, local error or ICMP error has no target latency.
                // Never represent such outcomes with a latency value (and never as zero).
                throw new ArgumentException(
                    $"Outcome {outcome} cannot carry a round-trip time.", nameof(roundTripTime));
            }
        }
        else if (outcome.IsTargetResponse())
        {
            throw new ArgumentException(
                $"Outcome {outcome} is a response from the target and requires a round-trip time.",
                nameof(roundTripTime));
        }

        if (completedAt < sentAt)
        {
            throw new ArgumentException("A request cannot complete before it was sent.", nameof(completedAt));
        }

        ContextId = contextId;
        SequenceNumber = sequenceNumber;
        SentAt = sentAt;
        CompletedAt = completedAt;
        SentAtUtc = sentAtUtc;
        Outcome = outcome;
        RoundTripTime = roundTripTime;
        Origin = origin;
        DnsResponseCode = dnsResponseCode;
        DnsUsedTcp = dnsUsedTcp;
    }

    /// <summary>The <see cref="MonitoringContext.Id"/> the request was sent in.</summary>
    public Guid ContextId { get; }

    /// <summary>Strictly increasing per context, assigned when the request is sent. Starts at 1.</summary>
    public long SequenceNumber { get; }

    /// <summary>Monotonic send time.</summary>
    public TimeSpan SentAt { get; }

    /// <summary>Monotonic completion time.</summary>
    public TimeSpan CompletedAt { get; }

    /// <summary>Wall-clock send time (display only).</summary>
    public DateTimeOffset SentAtUtc { get; }

    public ProbeOutcome Outcome { get; }

    /// <summary>
    /// Measured response time of the target. Null whenever the target did not answer
    /// (timeout, ICMP error, local error, cancellation) — never zero as a placeholder.
    /// </summary>
    public TimeSpan? RoundTripTime { get; }

    public SampleOrigin Origin { get; }

    /// <summary>DNS only: RCODE of the final response, when one was received.</summary>
    public int? DnsResponseCode { get; }

    /// <summary>DNS only: the final answer came over TCP after a truncated UDP reply.</summary>
    public bool DnsUsedTcp { get; }
}
