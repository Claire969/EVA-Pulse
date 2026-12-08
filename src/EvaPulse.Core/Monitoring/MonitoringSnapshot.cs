using EvaPulse.Core.Models;
using EvaPulse.Core.Statistics;

namespace EvaPulse.Core.Monitoring;

/// <summary>Lifecycle state of the monitoring engine.</summary>
public enum MonitoringState
{
    Stopped,
    Running,
}

/// <summary>Status of one probe.</summary>
public enum ProbeRunStatus
{
    /// <summary>Disabled in settings.</summary>
    Disabled,

    /// <summary>Sending requests to its current target.</summary>
    Active,

    /// <summary>Running but not sending: see <see cref="ProbeSnapshot.IdleReason"/>.</summary>
    Idle,

    /// <summary>Monitoring stopped.</summary>
    Stopped,
}

/// <summary>Point-in-time view of one probe.</summary>
public sealed record ProbeSnapshot
{
    public required ProbeKind Kind { get; init; }

    public required ProbeRunStatus Status { get; init; }

    public required ProbeIdleReason IdleReason { get; init; }

    /// <summary>
    /// Statistics of the current context, or — when the probe is idle or stopped — of the last
    /// context that ran. Null when no context ever ran.
    /// </summary>
    public required StatisticsSnapshot? Statistics { get; init; }

    /// <summary>True when <see cref="Statistics"/> belongs to a context that has ended.</summary>
    public required bool StatisticsFromEndedContext { get; init; }

    /// <summary>
    /// When the statistics stopped being updated (context ended or monitoring stopped), wall-clock UTC.
    /// Null while they are live.
    /// </summary>
    public required DateTimeOffset? StatisticsEndedAtUtc { get; init; }

    /// <summary>
    /// The statistics are no longer live: show them greyed out with <see cref="StatisticsEndedAtUtc"/>,
    /// never as the current state of the network.
    /// </summary>
    public bool StatisticsStale => Statistics is not null && (StatisticsFromEndedContext || Status == ProbeRunStatus.Stopped);

    /// <summary>Number of contexts started in this session (1 + reconnections / configuration changes).</summary>
    public required int ContextsStarted { get; init; }

    /// <summary>Schedule slots skipped because the loop was at least one interval late (e.g. system sleep).</summary>
    public required long MissedSlots { get; init; }

    /// <summary>
    /// Requests for which the probe implementation did not finish within the hard deadline.
    /// They were recorded as timeouts; a non-zero value indicates a misbehaving probe.
    /// </summary>
    public required long AbandonedAttempts { get; init; }

    /// <summary>Exceptions thrown by the probe implementation (recorded as local errors).</summary>
    public required long ProbeExceptions { get; init; }

    /// <summary>
    /// Abandoned probe calls that have still not returned. Capped: when the cap is reached the probe
    /// stops sending (slots are skipped) until calls return, so abandoned tasks cannot pile up.
    /// </summary>
    public required int AbandonedStillRunning { get; init; }

    /// <summary>True when sending is suspended because <see cref="AbandonedStillRunning"/> reached the cap.</summary>
    public required bool SendingSuspended { get; init; }

    /// <summary>
    /// Failed requests that were in flight while the computer was suspended or frozen
    /// (they lasted far longer than the timeout). Recorded as cancelled, not as loss.
    /// </summary>
    public required long SuspendedAttempts { get; init; }

    /// <summary>
    /// Phase 6.4 review: last route check of this probe's stream (Pulse Core). Classic probes follow the system route
    /// (Automatic) and are labelled with this verdict, never refused; <c>NotChecked</c> when no verifier is available.
    /// </summary>
    public EvaPulse.Core.Pulse.RouteVerdict Route { get; init; } = EvaPulse.Core.Pulse.RouteVerdict.NotChecked;
}

/// <summary>Point-in-time view of the whole engine.</summary>
public sealed record MonitoringSnapshot
{
    public required MonitoringState State { get; init; }

    /// <summary>Monotonic start time of the current or last session; null if never started.</summary>
    public required TimeSpan? SessionStartedAt { get; init; }

    /// <summary>Duration of the current session, or of the last one once stopped.</summary>
    public required TimeSpan SessionDuration { get; init; }

    public required IReadOnlyDictionary<ProbeKind, ProbeSnapshot> Probes { get; init; }
}

/// <summary>Kinds of engine events (consumed by the event log in Phase 3).</summary>
public enum MonitoringEventKind
{
    SessionStarted,
    SessionStopped,
    ContextStarted,
    ContextEnded,
    ProbeIdle,

    /// <summary>Windows reported that the computer is going to sleep or hibernate (native notification).</summary>
    SystemSuspending,

    /// <summary>
    /// Windows reported that the computer resumed (native notification). All probes restart with
    /// new contexts, so statistics from before and after the sleep are never mixed.
    /// </summary>
    SystemResumed,

    /// <summary>
    /// The schedule ran late (heavy load, a short freeze, or a sleep). Timing alone does not prove an
    /// OS resume: <see cref="SystemResumed"/> is the only resume signal. <see cref="MonitoringEvent.Duration"/>
    /// is the pause; <see cref="MonitoringEvent.Count"/> the slots skipped. Skipped slots are not loss.
    /// </summary>
    ScheduleGap,

    /// <summary>
    /// Phase 6.4.1: the route check of a probe changed (transition, deduplicated by the stream). <see cref="MonitoringEvent.Detail"/>
    /// is the new verdict name (Matched, Mismatch, Unavailable, NotChecked).
    /// </summary>
    RouteChanged,
}

/// <summary>An engine event. Raised outside of internal locks, possibly on a thread-pool thread.</summary>
public sealed record MonitoringEvent(
    MonitoringEventKind Kind,
    DateTimeOffset TimestampUtc,
    ProbeKind? Probe = null,
    MonitoringContext? Context = null,
    ProbeIdleReason IdleReason = ProbeIdleReason.None,
    string? Detail = null,
    TimeSpan? Duration = null,
    long? Count = null);

/// <summary>Samples returned for the chart.</summary>
/// <param name="ContextId">Context the samples belong to; null when no context exists.</param>
/// <param name="Samples">Finalized samples in send order.</param>
public sealed record SampleBatch(Guid? ContextId, IReadOnlyList<Statistics.FinalizedSample> Samples)
{
    public static readonly SampleBatch Empty = new(null, []);
}
