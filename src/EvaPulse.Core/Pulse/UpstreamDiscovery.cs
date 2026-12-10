using System.Net;
using System.Net.Sockets;

namespace EvaPulse.Core.Pulse;

// 6.5-m2 — bounded upstream hop discovery: ICMP echo requests with a limited TTL from the selected interface's own
// address, towards the configured Internet destination. ICMP "time exceeded" answers name the routers on the way; the
// first usable one after the gateway is the observed upstream hop. Discovery evidence only: never an RTT sample, never
// a loss, never claimed to be the ISP or a physical neighbour.

/// <summary>What one TTL-limited echo produced.</summary>
public enum HopStatus
{
    /// <summary>A router on the way answered "time exceeded" (its address is the hop).</summary>
    TimeExceeded,

    /// <summary>The destination itself answered (the TTL was enough to reach it).</summary>
    EchoReply,

    /// <summary>Nothing answered in time (hidden, filtered or rate-limited hop). Not a failure.</summary>
    NoReply,

    /// <summary>A router answered "destination unreachable".</summary>
    Unreachable,

    /// <summary>Could not be sent from this computer (source gone, no route, API error).</summary>
    LocalError,
}

/// <summary>One TTL-limited echo request, sent from <paramref name="Source"/> (the selected interface's address).</summary>
public sealed record HopRequest(IPAddress Source, IPAddress Destination, int Ttl, TimeSpan Timeout);

/// <summary>Answer to a <see cref="HopRequest"/>; <paramref name="From"/> is the answering address, when any.</summary>
public sealed record HopReply(HopStatus Status, IPAddress? From);

/// <summary>TTL-limited ICMP echo (platform service; faked in tests).</summary>
public interface IHopProbe
{
    Task<HopReply> ProbeAsync(HopRequest request, CancellationToken cancellationToken);
}

/// <summary>Bounds of one discovery run (documented; all traffic is towards one destination).</summary>
public sealed record UpstreamDiscoveryOptions
{
    /// <summary>TTL 1 is the gateway itself: discovery starts after it.</summary>
    public int FirstTtl { get; init; } = 2;

    /// <summary>Highest TTL tried (the upstream hop is near the gateway; beyond this nothing is claimed).</summary>
    public int MaxTtl { get; init; } = 8;

    /// <summary>Requests per TTL (a single lost answer must not skip a hop that does answer).</summary>
    public int AttemptsPerHop { get; init; } = 2;

    /// <summary>Wait for each answer.</summary>
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Upper bound of requests in one run: (MaxTtl − FirstTtl + 1) × AttemptsPerHop.</summary>
    public int MaximumRequests => Math.Max(0, MaxTtl - FirstTtl + 1) * AttemptsPerHop;
}

public enum UpstreamDiscoveryOutcome
{
    /// <summary>An intermediate hop after the gateway answered.</summary>
    Found,

    /// <summary>No usable intermediate hop answered within the bounds (hidden hops, filtered ICMP…): unavailable, not a failure.</summary>
    NotFound,

    /// <summary>The run could not be constrained to the selected interface (route elsewhere / unknown) or could not send.</summary>
    Unsupported,

    Cancelled,
}

/// <summary>Result of a discovery run.</summary>
/// <param name="Outcome">Outcome.</param>
/// <param name="Hop">The observed upstream hop (Found only).</param>
/// <param name="Ttl">TTL at which it answered.</param>
/// <param name="Detail">Short factual explanation (UI text).</param>
/// <param name="Requests">Requests actually sent.</param>
public sealed record UpstreamDiscoveryResult(UpstreamDiscoveryOutcome Outcome, IPAddress? Hop, int? Ttl, string Detail, int Requests);

/// <summary>The discovery algorithm (pure orchestration over <see cref="IHopProbe"/> and <see cref="IRouteVerifier"/>).</summary>
public static class UpstreamDiscovery
{
    /// <summary>
    /// A "time exceeded" sender that can be the upstream hop: an IPv4 unicast address that is not this computer, not the
    /// gateway, not the destination, not loopback / unspecified / broadcast / multicast / link-local.
    /// </summary>
    public static bool IsUsableHop(IPAddress? hop, IPAddress source, IPAddress? gateway, IPAddress destination)
    {
        if (hop is null || hop.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var b = hop.GetAddressBytes();
        if (IPAddress.IsLoopback(hop) || hop.Equals(IPAddress.Any) || hop.Equals(IPAddress.Broadcast)
            || b[0] >= 224 || (b[0] == 169 && b[1] == 254) || b[0] == 0)
        {
            return false;
        }

        return !hop.Equals(source) && !hop.Equals(gateway) && !hop.Equals(destination);
    }

    /// <summary>
    /// Runs one bounded discovery. The route from <paramref name="source"/> to <paramref name="destination"/> must be
    /// Windows' route through the selected interface (checked first; otherwise nothing is sent and the result is
    /// Unsupported). TTL <see cref="UpstreamDiscoveryOptions.FirstTtl"/> … <see cref="UpstreamDiscoveryOptions.MaxTtl"/>,
    /// <see cref="UpstreamDiscoveryOptions.AttemptsPerHop"/> each; the first usable "time exceeded" sender wins. The
    /// destination answering, a router's "unreachable", or the bounds being reached end the run without a hop.
    /// </summary>
    public static async Task<UpstreamDiscoveryResult> RunAsync(IHopProbe probe, IRouteVerifier? routes, string adapterId, IPAddress source,
        IPAddress? gateway, IPAddress destination, UpstreamDiscoveryOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(options);
        if (source.AddressFamily != AddressFamily.InterNetwork || destination.AddressFamily != AddressFamily.InterNetwork)
        {
            return new(UpstreamDiscoveryOutcome.Unsupported, null, null, "IPv4 only.", 0);
        }

        if (routes is null)
        {
            return new(UpstreamDiscoveryOutcome.Unsupported, null, null, "Route verification is not available: discovery cannot be kept on this interface.", 0);
        }

        var route = routes.Check(adapterId, source, destination);
        if (route.Verdict != RouteVerdict.Matched)
        {
            return new(UpstreamDiscoveryOutcome.Unsupported, null, null,
                route.Verdict == RouteVerdict.Mismatch
                    ? "Windows would route towards the Internet target through another interface: nothing sent."
                    : "No route from this interface towards the Internet target: nothing sent.", 0);
        }

        var sent = 0;
        try
        {
            for (var ttl = options.FirstTtl; ttl <= options.MaxTtl; ttl++)
            {
                for (var attempt = 0; attempt < options.AttemptsPerHop; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    sent++;
                    var reply = await probe.ProbeAsync(new HopRequest(source, destination, ttl, options.AttemptTimeout), cancellationToken).ConfigureAwait(false);
                    switch (reply.Status)
                    {
                        case HopStatus.TimeExceeded when IsUsableHop(reply.From, source, gateway, destination):
                            return new(UpstreamDiscoveryOutcome.Found, reply.From, ttl, $"Observed hop at TTL {ttl} (route discovery; not proof of the provider).", sent);
                        case HopStatus.TimeExceeded:
                            attempt = options.AttemptsPerHop; // the gateway or an unusable address: next TTL
                            break;
                        case HopStatus.EchoReply:
                            return new(UpstreamDiscoveryOutcome.NotFound, null, null,
                                $"The Internet target answered at TTL {ttl} before any intermediate hop: no upstream hop observed.", sent);
                        case HopStatus.Unreachable:
                            return new(UpstreamDiscoveryOutcome.NotFound, null, null,
                                $"A router reported the destination unreachable at TTL {ttl}: no upstream hop observed.", sent);
                        case HopStatus.LocalError:
                            return new(UpstreamDiscoveryOutcome.Unsupported, null, null, "The discovery requests could not be sent from this interface.", sent);
                        default:
                            break; // no reply: try again, then the next TTL (a hidden hop is not a failure)
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(UpstreamDiscoveryOutcome.Cancelled, null, null, "Discovery cancelled.", sent);
        }

        return new(UpstreamDiscoveryOutcome.NotFound, null, null,
            $"No intermediate hop answered up to TTL {options.MaxTtl} (hidden or filtered hops): set a manual target if needed.", sent);
    }
}

/// <summary>6.5-m2: resolution of a host-name target through the selected interface's own DNS server (bound).</summary>
/// <param name="AdapterId">Interface GUID.</param>
/// <param name="InterfaceIndex">Interface index (IP_UNICAST_IF), when known.</param>
/// <param name="Source">The interface's IPv4 address.</param>
/// <param name="Server">The interface's DNS server.</param>
/// <param name="Name">Host name.</param>
/// <param name="Timeout">Bounded wait.</param>
public sealed record HostResolveRequest(string AdapterId, int? InterfaceIndex, IPAddress Source, IPAddress Server, string Name, TimeSpan Timeout);

/// <summary>A-record lookup of a host name through one interface (platform service; faked in tests).</summary>
public interface IHostResolver
{
    /// <summary>The first IPv4 address of <see cref="HostResolveRequest.Name"/>, or null (no answer, no A record).</summary>
    Task<IPAddress?> ResolveAsync(HostResolveRequest request, CancellationToken cancellationToken);
}

/// <summary>6.5-m2: probe target text — an IPv4 address or a host name (no IPv6 in this phase).</summary>
public static class ProbeTargetText
{
    public static bool IsIpv4(string? text) =>
        text is not null && IPAddress.TryParse(text.Trim(), out var address) && address.AddressFamily == AddressFamily.InterNetwork
        && text.Trim().Count(c => c == '.') == 3;

    /// <summary>A DNS host name: 1–253 characters, labels of 1–63 letters, digits or hyphens (not at the ends), not all-numeric.</summary>
    public static bool IsHostName(string? text)
    {
        var name = text?.Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(name) || name.Length > 253 || IsIpv4(name) || name.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        var labels = name.Split('.');
        if (labels.All(l => l.All(char.IsAsciiDigit)))
        {
            return false; // a malformed address, not a name
        }

        return labels.All(l => l.Length is >= 1 and <= 63 && l[0] != '-' && l[^1] != '-' && l.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }
}
