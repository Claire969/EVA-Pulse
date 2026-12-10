using System.Net;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Models;

namespace EvaPulse.Core.Pulse;

/// <summary>Whether a consumer needs its measurements to leave through the requested interface.</summary>
public enum PulseRouteRequirement
{
    /// <summary>System routing is accepted; the verified route is reported as a label only.</summary>
    Automatic,

    /// <summary>
    /// The measurement must leave through the requested interface. When the route is known to go elsewhere (mismatch)
    /// or nowhere (unavailable), this consumer receives no sample (never a loss) and shows the route state instead.
    /// </summary>
    InterfaceConstrained,
}

/// <summary>How a consumer slower than the shared stream receives its samples.</summary>
public enum PulseCadencePolicy
{
    /// <summary>Every sample of the stream (the effective cadence may be faster than requested; reported explicitly).</summary>
    AllSamples,

    /// <summary>
    /// At most one sample per requested interval: the first sample sent in each interval bucket (anchored at the
    /// consumer's start). Selection depends on send time only, never on the outcome, so loss figures are not distorted.
    /// </summary>
    FirstPerInterval,
}

/// <summary>What one probe stream measures. Wire-affecting fields form the stream key (see <see cref="PulseCore"/>).</summary>
public sealed record PulseProbeDefinition
{
    /// <summary>ICMP echo or DNS query.</summary>
    public required ProbeProtocol Protocol { get; init; }

    /// <summary>Label of the measurement context (Gateway / Internet / Dns). Not part of the stream key.</summary>
    public required ProbeKind ContextKind { get; init; }

    /// <summary>Stable interface identifier (Windows interface GUID). Part of the key: interfaces never share a stream.</summary>
    public required string AdapterId { get; init; }

    /// <summary>Display name (not part of the key).</summary>
    public string? AdapterName { get; init; }

    /// <summary>Source address the request is sent from (part of the key; a new address is a new stream).</summary>
    public IPAddress? SourceAddress { get; init; }

    /// <summary>Target IP literal (ICMP destination, or DNS resolver).</summary>
    public required string Target { get; init; }

    /// <summary>Per-request timeout (part of the key: it changes what is measured).</summary>
    public required TimeSpan Timeout { get; init; }

    /// <summary>DNS only: queried name (type A, class IN, UDP with TCP fallback, port 53 — all fixed).</summary>
    public string? DnsQueryName { get; init; }

    /// <summary>Label stored in the measurement context (not part of the key; the stream reports the verified route).</summary>
    public bool InterfaceBindingGuaranteed { get; init; }

    /// <summary>Transport implementation; null = the core's default for <see cref="Protocol"/>. Part of the key (identity).</summary>
    public IProbe? Transport { get; init; }
}

/// <summary>A consumer's request for a recurring measurement (a lease).</summary>
public sealed record PulseSubscription
{
    /// <summary>Stable consumer identity (e.g. "classic:gateway", "ip:&lt;instance&gt;"). Subscribing again with it updates the lease.</summary>
    public required string ConsumerId { get; init; }

    /// <summary>Human-readable name for the future manager ("IP — Ethernet").</summary>
    public required string ConsumerName { get; init; }

    /// <summary>Why it measures ("Classic monitoring: gateway", "IP instance ping").</summary>
    public required string Purpose { get; init; }

    public required PulseProbeDefinition Probe { get; init; }

    /// <summary>Requested cadence (100 ms .. 1 h).</summary>
    public required TimeSpan Interval { get; init; }

    /// <summary>Rolling statistics window of this consumer's view.</summary>
    public TimeSpan StatisticsWindow { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Phase 6.4 review: <see cref="PulseCadencePolicy.FirstPerInterval"/> by default, so a faster consumer of the same
    /// stream never changes this consumer's sampling. Applied only while the stream runs faster than this consumer's
    /// interval; <see cref="PulseCadencePolicy.AllSamples"/> is an explicit opt-in.
    /// </summary>
    public PulseCadencePolicy CadencePolicy { get; init; } = PulseCadencePolicy.FirstPerInterval;

    public PulseRouteRequirement Route { get; init; } = PulseRouteRequirement.Automatic;

    /// <summary>Reasons the subscription is invalid (empty when valid).</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(ConsumerId))
        {
            errors.Add("A consumer id is required.");
        }

        if (Probe is null)
        {
            errors.Add("A probe definition is required.");
            return errors;
        }

        if (Interval < PulseCore.MinimumInterval || Interval > PulseCore.MaximumInterval)
        {
            errors.Add("The interval must be between 100 ms and 1 h.");
        }

        if (Probe.Timeout < TimeSpan.FromMilliseconds(50) || Probe.Timeout > TimeSpan.FromSeconds(60))
        {
            errors.Add("The timeout must be between 50 ms and 60 s.");
        }

        if (StatisticsWindow <= TimeSpan.Zero)
        {
            errors.Add("The statistics window must be positive.");
        }

        if (string.IsNullOrWhiteSpace(Probe.AdapterId) || string.IsNullOrWhiteSpace(Probe.Target))
        {
            errors.Add("An interface and a target are required.");
        }

        if (Probe.Protocol == ProbeProtocol.Dns && string.IsNullOrWhiteSpace(Probe.DnsQueryName))
        {
            errors.Add("A DNS probe needs a query name.");
        }

        if (Probe.Protocol != ProbeProtocol.Dns && Probe.DnsQueryName is not null)
        {
            errors.Add("Only DNS probes have a query name.");
        }

        if (Probe.Protocol == ProbeProtocol.Dns && Probe.ContextKind != ProbeKind.Dns)
        {
            errors.Add("A DNS probe must use the Dns context kind.");
        }

        return errors;
    }
}

// ----- Route verification ---------------------------------------------------------------------------------

/// <summary>What the system's routing decision says about an intended interface.</summary>
public enum RouteVerdict
{
    /// <summary>No verifier, or not checked yet: the path is unknown (never presented as interface-specific).</summary>
    NotChecked,

    /// <summary>
    /// Windows' route decision for (source, destination) names the intended interface. This is a route check made just
    /// before the send, not proof of the packet's egress (capture: WINDOWS_VALIDATION §30). Only DNS sockets are also
    /// bound to the interface (<c>IP_UNICAST_IF</c>); ICMP is bound to the source address only.
    /// </summary>
    Matched,

    /// <summary>The route chosen for (source, destination) leaves through another interface.</summary>
    Mismatch,

    /// <summary>No route from that source to the destination (or the source / interface is missing).</summary>
    Unavailable,
}

/// <summary>Result of one route check.</summary>
/// <param name="Verdict">Verdict.</param>
/// <param name="IntendedInterfaceIndex">Index of the intended interface, when known (used to pin DNS sockets).</param>
/// <param name="ActualInterfaceIndex">Index of the interface the system would use, when known.</param>
/// <param name="Detail">Short English explanation.</param>
public sealed record RouteCheck(RouteVerdict Verdict, int? IntendedInterfaceIndex, int? ActualInterfaceIndex, string? Detail)
{
    public static RouteCheck NotChecked { get; } = new(RouteVerdict.NotChecked, null, null, null);

    /// <summary>
    /// 6.5-m2: the next hop (gateway) of the route Windows selected, when the check found one; null for an on-link
    /// destination or when unknown. This is Windows' own route selection among several gateways / metrics.
    /// </summary>
    public IPAddress? NextHop { get; init; }

    /// <summary>True for a mismatch or an unavailable route (constrained consumers get no sample).</summary>
    public bool Refuses => Verdict is RouteVerdict.Mismatch or RouteVerdict.Unavailable;
}

/// <summary>
/// Checks which interface the system would use for a request (read-only: never changes routes, weak-host flags,
/// firewall, privileges or adapters). Implemented by the platform layer.
/// </summary>
public interface IRouteVerifier
{
    RouteCheck Check(string adapterId, IPAddress? source, IPAddress destination);
}

// ----- Events, states and snapshots -------------------------------------------------------------------------

/// <summary>Stream events forwarded to its consumers.</summary>
public enum PulseStreamEventKind
{
    /// <summary>The schedule was late by at least the reportable gap (sleep, heavy load); slots were skipped, not lost.</summary>
    ScheduleGap,

    /// <summary>The stream started a new measurement context (renewal): consumer statistics restarted.</summary>
    ContextRenewed,

    /// <summary>
    /// Phase 6.4.1: the route check verdict changed (transition only: raised once per change, never per send).
    /// <see cref="PulseStreamEvent.Route"/> holds the new check.
    /// </summary>
    RouteChanged,
}

public sealed record PulseStreamEvent(PulseStreamEventKind Kind, DateTimeOffset AtUtc, TimeSpan Duration = default, long Count = 0, RouteCheck? Route = null);

/// <summary>State of one stream (engine state, never target health).</summary>
public enum PulseStreamState
{
    /// <summary>Sending at its effective cadence.</summary>
    Active,

    /// <summary>Every consumer is paused: nothing is sent.</summary>
    Waiting,

    /// <summary>Explicitly suspended (stays so until explicitly resumed).</summary>
    Suspended,

    /// <summary>Global monitoring pause.</summary>
    Paused,

    /// <summary>Not sending because every active consumer requires the interface and the route is not verified.</summary>
    RouteRefused,

    /// <summary>The transport stopped returning (abandoned calls at the limit): slots are skipped.</summary>
    Faulted,
}

/// <summary>State of one consumer's view.</summary>
public enum PulseConsumerState
{
    Active,

    /// <summary>This consumer is paused (its own pause).</summary>
    Paused,

    /// <summary>Not receiving: the stream is suspended or monitoring is globally paused.</summary>
    Waiting,

    /// <summary>Interface-constrained and the route leaves through another interface.</summary>
    RouteMismatch,

    /// <summary>Interface-constrained and there is no route from its source.</summary>
    RouteUnavailable,

    /// <summary>The lease was released (frozen view).</summary>
    Released,
}

/// <summary>Scheduler health (engine, not network).</summary>
public enum PulseSchedulerHealth
{
    /// <summary>No stream: zero probes is idle, not an error.</summary>
    Idle,

    Healthy,

    /// <summary>A stream is faulted or backpressure skipped slots recently.</summary>
    Degraded,

    /// <summary>The scheduler loop failed (should never happen; reported, not hidden).</summary>
    Faulted,

    /// <summary>Disposed (application quit).</summary>
    Stopped,
}

public sealed record PulseConsumerSnapshot(
    string ConsumerId,
    string Name,
    string Purpose,
    TimeSpan RequestedInterval,
    PulseCadencePolicy CadencePolicy,
    PulseRouteRequirement Route,
    bool IsPaused,
    PulseConsumerState State)
{
    /// <summary>Phase 6.4.1: shared sends attributed to this consumer since it joined (samples, not packets).</summary>
    public long Samples { get; init; }

    /// <summary>Shared sends not attributed to it (cadence policy, or route not matched for a constrained consumer).</summary>
    public long Excluded { get; init; }

    /// <summary>Latest finalized result attributed to this consumer (null: none yet).</summary>
    public ProbeOutcome? LastOutcome { get; init; }

    public TimeSpan? LastRoundTrip { get; init; }
}

public sealed record PulseStreamSnapshot
{
    public required string StreamId { get; init; }

    public required ProbeProtocol Protocol { get; init; }

    public required string AdapterId { get; init; }

    public required string AdapterName { get; init; }

    public required string? SourceAddress { get; init; }

    public required string Target { get; init; }

    public required string? DnsQueryName { get; init; }

    public required string TransportName { get; init; }

    /// <summary>Fastest active requested cadence (null while nothing is active).</summary>
    public required TimeSpan? EffectiveInterval { get; init; }

    public required TimeSpan Timeout { get; init; }

    public required PulseStreamState State { get; init; }

    public required bool IsSuspended { get; init; }

    public required Guid ContextId { get; init; }

    public required IReadOnlyList<PulseConsumerSnapshot> Consumers { get; init; }

    public required RouteCheck Route { get; init; }

    public required ProbeOutcome? LastOutcome { get; init; }

    public required DateTimeOffset? LastSampleAtUtc { get; init; }

    /// <summary>Round-trip time of the last result when it was a success (null otherwise).</summary>
    public TimeSpan? LastRoundTrip { get; init; }

    /// <summary>
    /// Phase 6.4.1: real transport dispatches of this stream (one per shared send). Not a packet count: the OS may reject
    /// a dispatch, and a DNS query can fall back to TCP.
    /// </summary>
    public long Dispatches { get; init; }

    /// <summary>Monotonic time of the last dispatch (engine clock); null when nothing was dispatched yet.</summary>
    public TimeSpan? LastDispatchAt { get; init; }

    /// <summary>DNS sockets bound to the interface (<c>IP_UNICAST_IF</c>): enforced binding, not only a route check.</summary>
    public bool InterfacePinned { get; init; }

    public required long Sent { get; init; }

    public required int InFlight { get; init; }

    public required long Skipped { get; init; }

    public required long MissedSlots { get; init; }

    public required long AbandonedAttempts { get; init; }

    public required long TransportExceptions { get; init; }

    public required long RouteRefusals { get; init; }

    public required long BackpressureSkips { get; init; }
}

/// <summary>
/// Read-only, immutable view of the engine for a future Pulse Core Manager. Taking it never sends anything.
/// </summary>
public sealed record PulseCoreSnapshot
{
    public required bool IsPaused { get; init; }

    public required PulseSchedulerHealth Health { get; init; }

    public required IReadOnlyList<PulseStreamSnapshot> Streams { get; init; }

    public required int ActiveStreams { get; init; }

    public required int Consumers { get; init; }

    /// <summary>Streams with more than one consumer (requests saved by sharing).</summary>
    public required int SharedStreams { get; init; }

    public required int InFlight { get; init; }

    /// <summary>Equivalent requests that were not sent twice thanks to sharing (consumers − streams, over time: per send).</summary>
    public required long SendsSavedBySharing { get; init; }

    public required long TotalSent { get; init; }

    /// <summary>Phase 6.4.1: real dispatches since start (monotonic).</summary>
    public long TotalDispatches { get; init; }
}

/// <summary>Phase 6.4.1: one real transport dispatch of a stream.</summary>
/// <param name="StreamId">The stream that dispatched (one event per shared send).</param>
/// <param name="StreamDispatch">The stream's dispatch number (1, 2, …).</param>
/// <param name="TotalDispatch">The core's dispatch number.</param>
/// <param name="At">Monotonic engine time.</param>
public sealed record PulseDispatchEventArgs(string StreamId, long StreamDispatch, long TotalDispatch, TimeSpan At);

/// <summary>Engine limits (bounded concurrency, fairness).</summary>
public sealed record PulseCoreOptions
{
    /// <summary>Most requests in flight across every stream.</summary>
    public int MaxInFlight { get; init; } = 256;

    /// <summary>Most requests in flight per interface.</summary>
    public int MaxInFlightPerInterface { get; init; } = 96;

    /// <summary>
    /// True: no background loop — the owner calls <see cref="PulseCore.RunDue"/> (deterministic tests, single-threaded
    /// hosts). False (default): the core's own scheduler loop wakes at the next due slot.
    /// </summary>
    public bool ManualScheduling { get; init; }

    /// <summary>Retained raw history per measurement context.</summary>
    public TimeSpan RetainedHistory { get; init; } = TimeSpan.FromMinutes(15);
}
