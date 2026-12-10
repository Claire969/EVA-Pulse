using System.Globalization;
using System.Net;
using EvaPulse.Core.Models;

namespace EvaPulse.Core.Ipv4;

// r5.4.4 — optional single-address availability check (Configuration Overlay "Check"). One target, one explicit
// action, bounded; never a scan, never continuous, never on another interface. Pure rules here; the transports
// (ARP, ICMP, TCP connect) are platform services, faked in tests.

/// <summary>How one method of the availability check looked for another device.</summary>
public enum AvailabilityMethod
{
    Arp,
    Icmp,
    Tcp,
}

/// <summary>What one method observed. Only <see cref="Answered"/> and <see cref="Refused"/> are evidence of a device.</summary>
public enum AvailabilityStatus
{
    Pending,
    Running,

    /// <summary>A device answered (ARP reply, echo reply, TCP connection accepted).</summary>
    Answered,

    /// <summary>A device actively refused / reset the TCP connection: a host is there (the port is closed).</summary>
    Refused,

    /// <summary>Nothing answered within the bounded time. Not a proof that the address is free.</summary>
    NoReply,

    /// <summary>An answer whose origin is uncertain (neighbour cache, proxy ARP, router reply).</summary>
    Ambiguous,

    /// <summary>The method does not apply to this address (own address, off-link, not an on-link target).</summary>
    NotApplicable,

    /// <summary>The method could not be used here (no transport, interface down, no usable source).</summary>
    Unavailable,

    Cancelled,

    /// <summary>The method failed locally (error reported in the detail).</summary>
    Error,
}

/// <summary>Overall reading of a check.</summary>
public enum AvailabilitySummary
{
    NotRun,
    Running,

    /// <summary>Checking is meaningless here (own address, return to DHCP…).</summary>
    NotApplicable,

    /// <summary>At least one method observed a device using the address (or another local interface has it).</summary>
    ConflictEvidence,

    /// <summary>ARP and ICMP both ran on the link and nothing answered. Still not a guarantee.</summary>
    NoConflictDetected,

    /// <summary>The check could not be completed or an answer was ambiguous.</summary>
    Inconclusive,

    Cancelled,
}

/// <summary>Outcome of one TCP connect attempt, as seen by the socket.</summary>
public enum TcpReachability
{
    Connected,
    Refused,
    TimedOut,

    /// <summary>The stack reported the host or network unreachable (on-link: the address did not resolve).</summary>
    Unreachable,

    /// <summary>Could not be attempted (no source, interface down, socket not allowed).</summary>
    Unavailable,

    Error,
}

/// <summary>One TCP reachability attempt, bound to the interface's own source address and index.</summary>
/// <param name="AdapterId">Interface GUID.</param>
/// <param name="InterfaceIndex">Interface index for IP_UNICAST_IF (null: bind to the source only).</param>
/// <param name="Source">The interface's current IPv4 address.</param>
/// <param name="Target">Checked address.</param>
/// <param name="Port">TCP port.</param>
/// <param name="Timeout">Bounded wait.</param>
public sealed record TcpReachabilityRequest(string AdapterId, int? InterfaceIndex, IPAddress Source, IPAddress Target, int Port, TimeSpan Timeout);

/// <summary>
/// TCP connect check (connect, then close at once): no data, no credentials, no protocol login. Implemented by the
/// platform layer; faked in tests.
/// </summary>
public interface ITcpReachabilityProbe
{
    Task<TcpReachability> ConnectAsync(TcpReachabilityRequest request, CancellationToken cancellationToken);
}

/// <summary>One row of the check, as shown.</summary>
/// <param name="Method">Method.</param>
/// <param name="Port">TCP port (null for ARP / ICMP).</param>
/// <param name="Status">What happened.</param>
/// <param name="Detail">Short factual detail.</param>
public sealed record AvailabilityRow(AvailabilityMethod Method, int? Port, AvailabilityStatus Status, string Detail)
{
    public string Label => Method switch
    {
        AvailabilityMethod.Arp => "ARP",
        AvailabilityMethod.Icmp => "Ping",
        _ => string.Create(CultureInfo.InvariantCulture, $"TCP {Port}{(AvailabilityRules.PortName(Port) is { } n ? " · " + n : string.Empty)}"),
    };

    public bool IsEvidence => Status is AvailabilityStatus.Answered or AvailabilityStatus.Refused;

    public bool IsDone => Status is not (AvailabilityStatus.Pending or AvailabilityStatus.Running);
}

/// <summary>Classification of each method's answer and of the whole check. Pure.</summary>
public static class AvailabilityRules
{
    /// <summary>The fixed TCP ports of the check (reachability only; the port says nothing certain about the service).</summary>
    public static IReadOnlyList<int> TcpPorts { get; } = [22, 80, 443, 445, 3389];

    /// <summary>Upper bound for one TCP attempt.</summary>
    public static readonly TimeSpan TcpTimeout = TimeSpan.FromSeconds(1.5);

    /// <summary>Upper bound for the ICMP echo.</summary>
    public static readonly TimeSpan IcmpTimeout = TimeSpan.FromSeconds(1);

    /// <summary>Upper bound for the ARP request.</summary>
    public static readonly TimeSpan ArpTimeout = TimeSpan.FromSeconds(3);

    public static string? PortName(int? port) => port switch
    {
        22 => "SSH",
        80 => "HTTP",
        443 => "HTTPS",
        445 => "SMB",
        3389 => "RDP",
        _ => null,
    };

    /// <summary>The rows of a check, all pending (the order in which they are shown).</summary>
    public static IReadOnlyList<AvailabilityRow> Plan() =>
        [new(AvailabilityMethod.Arp, null, AvailabilityStatus.Pending, string.Empty),
         new(AvailabilityMethod.Icmp, null, AvailabilityStatus.Pending, string.Empty),
         .. TcpPorts.Select(p => new AvailabilityRow(AvailabilityMethod.Tcp, p, AvailabilityStatus.Pending, string.Empty))];

    /// <summary>All rows of a check that cannot run (own address, off-link, disconnected…), with the reason.</summary>
    public static IReadOnlyList<AvailabilityRow> Skipped(AvailabilityStatus status, string reason) =>
        Plan().Select(r => r with { Status = status, Detail = reason }).ToArray();

    public static AvailabilityRow FromArp(AddressCheck? check) => check is null
        ? new(AvailabilityMethod.Arp, null, AvailabilityStatus.Unavailable, "ARP is not available here.")
        : check.Outcome switch
    {
        AddressCheckOutcome.InUse => new(AvailabilityMethod.Arp, null, AvailabilityStatus.Answered, check.Message),
        AddressCheckOutcome.Ambiguous => new(AvailabilityMethod.Arp, null, AvailabilityStatus.Ambiguous, check.Message),
        AddressCheckOutcome.NoAnswer => new(AvailabilityMethod.Arp, null, AvailabilityStatus.NoReply, "No ARP reply."),
        AddressCheckOutcome.ThisComputer => new(AvailabilityMethod.Arp, null, AvailabilityStatus.NotApplicable, check.Message),
        _ => new(AvailabilityMethod.Arp, null, AvailabilityStatus.Unavailable, check.Message),
    };

    public static AvailabilityRow FromIcmp(ProbeOutcome? outcome, TimeSpan? rtt = null) => outcome switch
    {
        null => new(AvailabilityMethod.Icmp, null, AvailabilityStatus.Unavailable, "ICMP is not available here."),
        ProbeOutcome.Success => new(AvailabilityMethod.Icmp, null, AvailabilityStatus.Answered,
            rtt is { } t ? string.Create(CultureInfo.InvariantCulture, $"Echo reply ({t.TotalMilliseconds:0} ms).") : "Echo reply."),
        ProbeOutcome.Timeout => new(AvailabilityMethod.Icmp, null, AvailabilityStatus.NoReply, "No echo reply."),
        ProbeOutcome.IcmpUnreachable => new(AvailabilityMethod.Icmp, null, AvailabilityStatus.NoReply, "Unreachable (no host answered)."),
        _ => new(AvailabilityMethod.Icmp, null, AvailabilityStatus.Error, "The echo could not be sent."),
    };

    public static AvailabilityRow FromTcp(int port, TcpReachability result) => result switch
    {
        TcpReachability.Connected => new(AvailabilityMethod.Tcp, port, AvailabilityStatus.Answered, "Connection accepted (closed at once)."),
        TcpReachability.Refused => new(AvailabilityMethod.Tcp, port, AvailabilityStatus.Refused, "Refused: a host answered (port closed)."),
        TcpReachability.TimedOut => new(AvailabilityMethod.Tcp, port, AvailabilityStatus.NoReply, "No answer."),
        TcpReachability.Unreachable => new(AvailabilityMethod.Tcp, port, AvailabilityStatus.NoReply, "Unreachable (the address did not resolve)."),
        TcpReachability.Unavailable => new(AvailabilityMethod.Tcp, port, AvailabilityStatus.Unavailable, "Could not be attempted."),
        _ => new(AvailabilityMethod.Tcp, port, AvailabilityStatus.Error, "Connection error."),
    };

    /// <summary>
    /// Reading of a finished (or interrupted) check. Evidence wins; "no conflict detected" needs ARP and ICMP both
    /// executed without an answer and nothing ambiguous; anything else is inconclusive.
    /// </summary>
    public static AvailabilitySummary Summarize(IReadOnlyList<AvailabilityRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return AvailabilitySummary.NotRun;
        }

        if (rows.Any(r => r.IsEvidence))
        {
            return AvailabilitySummary.ConflictEvidence;
        }

        if (rows.Any(r => r.Status == AvailabilityStatus.Cancelled))
        {
            return AvailabilitySummary.Cancelled;
        }

        if (rows.Any(r => !r.IsDone))
        {
            return AvailabilitySummary.Running;
        }

        if (rows.All(r => r.Status == AvailabilityStatus.NotApplicable))
        {
            return AvailabilitySummary.NotApplicable;
        }

        var arp = rows.FirstOrDefault(r => r.Method == AvailabilityMethod.Arp);
        var icmp = rows.FirstOrDefault(r => r.Method == AvailabilityMethod.Icmp);
        return arp?.Status == AvailabilityStatus.NoReply && icmp?.Status == AvailabilityStatus.NoReply
               && !rows.Any(r => r.Status is AvailabilityStatus.Ambiguous or AvailabilityStatus.Error)
            ? AvailabilitySummary.NoConflictDetected
            : AvailabilitySummary.Inconclusive;
    }

    /// <summary>One concise line for the overlay.</summary>
    public static string SummaryText(AvailabilitySummary summary, IPAddress candidate) => summary switch
    {
        AvailabilitySummary.Running => $"Looking for another device using {candidate}…",
        AvailabilitySummary.ConflictEvidence => $"A device answered for {candidate}: conflict likely.",
        AvailabilitySummary.NoConflictDetected => "No conflict detected (not a guarantee: a device that is off or filtering does not answer).",
        AvailabilitySummary.Inconclusive => "Incomplete check: no proof either way.",
        AvailabilitySummary.NotApplicable => "Not applicable to this address.",
        AvailabilitySummary.Cancelled => "Check cancelled.",
        _ => string.Empty,
    };
}
