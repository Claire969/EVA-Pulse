using EvaPulse.Core.Models;

namespace EvaPulse.Core.Monitoring;

/// <summary>One request handed to an <see cref="Abstractions.IProbe"/>.</summary>
/// <param name="Context">Target, source address, adapter and (for DNS) query name.</param>
/// <param name="SequenceNumber">Sequence number within the context.</param>
/// <param name="Timeout">Time after which the probe must report <see cref="ProbeOutcome.Timeout"/>.</param>
/// <param name="InterfaceIndex">
/// Phase 6.4: index of the interface the request must leave through, when the caller requires it and the transport can
/// enforce it (DNS sockets: IP_UNICAST_IF). Null: source-address binding only.
/// </param>
public sealed record ProbeRequest(MonitoringContext Context, long SequenceNumber, TimeSpan Timeout, int? InterfaceIndex = null);

/// <summary>
/// What a probe observed. Factory methods enforce the same rules as <see cref="ProbeResult"/>:
/// a response time exists only when the target answered.
/// </summary>
public sealed record ProbeResponse
{
    /// <summary>The target did not answer before the timeout.</summary>
    public static readonly ProbeResponse Timeout = new(ProbeOutcome.Timeout, null, null, false);

    private ProbeResponse(ProbeOutcome outcome, TimeSpan? roundTripTime, int? dnsResponseCode, bool dnsUsedTcp)
    {
        Outcome = outcome;
        RoundTripTime = roundTripTime;
        DnsResponseCode = dnsResponseCode;
        DnsUsedTcp = dnsUsedTcp;
    }

    public ProbeOutcome Outcome { get; }

    public TimeSpan? RoundTripTime { get; }

    public int? DnsResponseCode { get; }

    public bool DnsUsedTcp { get; }

    /// <summary>ICMP echo reply, or DNS NOERROR answer.</summary>
    public static ProbeResponse Success(TimeSpan roundTripTime, int? dnsResponseCode = null, bool dnsUsedTcp = false) =>
        Responded(ProbeOutcome.Success, roundTripTime, dnsResponseCode, dnsUsedTcp);

    /// <summary>The target answered (DNS error answers included), after <paramref name="roundTripTime"/>.</summary>
    public static ProbeResponse Responded(ProbeOutcome outcome, TimeSpan roundTripTime, int? dnsResponseCode = null, bool dnsUsedTcp = false)
    {
        if (!outcome.IsTargetResponse())
        {
            throw new ArgumentException($"{outcome} is not a response from the target.", nameof(outcome));
        }

        if (roundTripTime < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(roundTripTime), roundTripTime, "Round-trip time cannot be negative.");
        }

        return new ProbeResponse(outcome, roundTripTime, dnsResponseCode, dnsUsedTcp);
    }

    /// <summary>The target did not answer (timeout, ICMP error, local error).</summary>
    public static ProbeResponse NoResponse(ProbeOutcome outcome)
    {
        if (outcome.IsTargetResponse() || outcome == ProbeOutcome.Cancelled)
        {
            throw new ArgumentException($"{outcome} cannot be reported as a non-response.", nameof(outcome));
        }

        return outcome == ProbeOutcome.Timeout ? Timeout : new ProbeResponse(outcome, null, null, false);
    }
}
