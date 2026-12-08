namespace EvaPulse.Core.Models;

/// <summary>
/// Final outcome of one probe request.
/// </summary>
/// <remarks>
/// A request that is still in flight has no outcome yet: pending requests are never
/// represented by this enum and are never counted as failures.
/// </remarks>
public enum ProbeOutcome
{
    /// <summary>
    /// ICMP: echo reply received from the target.
    /// DNS: the server answered with NOERROR (the name resolved).
    /// </summary>
    Success,

    /// <summary>No response before the configured timeout.</summary>
    Timeout,

    /// <summary>
    /// ICMP: an ICMP error came back instead of an echo reply
    /// (destination/host/network unreachable, TTL expired...).
    /// The target itself did not answer.
    /// </summary>
    IcmpUnreachable,

    /// <summary>The request could not be sent: no route, adapter down, socket error.</summary>
    LocalError,

    /// <summary>DNS: the server answered NXDOMAIN (name does not exist).</summary>
    DnsNameError,

    /// <summary>DNS: the server answered SERVFAIL.</summary>
    DnsServerFailure,

    /// <summary>DNS: the server answered REFUSED.</summary>
    DnsRefused,

    /// <summary>
    /// DNS: the server answered with another non-zero RCODE, or with a malformed reply.
    /// (Replies with a wrong transaction ID or question are ignored by the probe, not classified here.)
    /// </summary>
    DnsOtherResponseError,

    /// <summary>
    /// DNS: the UDP reply was truncated (TC bit) and the TCP retry failed.
    /// The server did respond over UDP, but resolution could not be completed.
    /// </summary>
    DnsTruncatedTcpFailed,

    /// <summary>
    /// The request was cancelled (monitoring stopped, adapter changed...).
    /// Never counted as a sent request, a failure or packet loss.
    /// </summary>
    Cancelled,
}

public static class ProbeOutcomeExtensions
{
    /// <summary>True for every outcome except <see cref="ProbeOutcome.Cancelled"/>.</summary>
    public static bool IsCompletedAttempt(this ProbeOutcome outcome) => outcome != ProbeOutcome.Cancelled;

    /// <summary>The request succeeded (ICMP reply / DNS name resolved).</summary>
    public static bool IsSuccess(this ProbeOutcome outcome) => outcome == ProbeOutcome.Success;

    /// <summary>The attempt completed and did not succeed. Cancelled is not a failure.</summary>
    public static bool IsFailure(this ProbeOutcome outcome) =>
        outcome != ProbeOutcome.Success && outcome != ProbeOutcome.Cancelled;

    /// <summary>
    /// True when the probed target itself answered, whatever the answer.
    /// ICMP: only a genuine echo reply. DNS: any DNS response from the server,
    /// including NXDOMAIN, SERVFAIL, REFUSED and truncated replies.
    /// This separates "is the DNS server responsive?" from "did resolution succeed?".
    /// </summary>
    public static bool IsTargetResponse(this ProbeOutcome outcome) => outcome switch
    {
        ProbeOutcome.Success => true,
        ProbeOutcome.DnsNameError => true,
        ProbeOutcome.DnsServerFailure => true,
        ProbeOutcome.DnsRefused => true,
        ProbeOutcome.DnsOtherResponseError => true,
        ProbeOutcome.DnsTruncatedTcpFailed => true,
        _ => false,
    };
}
