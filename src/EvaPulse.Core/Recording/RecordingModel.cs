namespace EvaPulse.Core.Recording;

// 6.5-m4 — explicit recording (Black Box). Pure contracts: what a recording session holds and what the shared storage
// boundary accepts. Nothing here touches the disk; the SQLite sink lives in EvaPulse.Storage. Recording is always an
// explicit user action: no type here is created by opening a widget, starting monitoring or restoring a layout.

/// <summary>Lifecycle of a recording session as stored.</summary>
public enum RecordingSessionState
{
    /// <summary>Open: the user pressed Record and has not stopped yet (or the application ended without finalizing).</summary>
    Recording,

    /// <summary>Stopped by the user (or by a bounded, documented finalization: Pulsator closed, application closed).</summary>
    Finalized,

    /// <summary>Found open at the next start-up: the process ended without finalizing (crash, power loss, kill).</summary>
    Interrupted,
}

/// <summary>Session header. Times are UTC.</summary>
public sealed record RecordingSessionInfo
{
    /// <summary>Storage schema version written with the session (see <see cref="RecordingSchema.Version"/>).</summary>
    public int SchemaVersion { get; init; } = RecordingSchema.Version;

    public required Guid Id { get; init; }

    /// <summary>User-editable name given at creation.</summary>
    public required string Name { get; init; }

    /// <summary>Recording module kind (e.g. "pulsator").</summary>
    public required string ModuleKind { get; init; }

    /// <summary>Module instance that records (several instances record independently).</summary>
    public required Guid ModuleInstanceId { get; init; }

    public required DateTimeOffset StartUtc { get; init; }

    public DateTimeOffset? EndUtc { get; init; }

    public RecordingSessionState State { get; init; } = RecordingSessionState.Recording;

    /// <summary>Why it ended ("stopped by the user", "Pulsator closed", "application closed", "interrupted").</summary>
    public string? EndReason { get; init; }

    public string? InterfaceId { get; init; }

    public string? InterfaceName { get; init; }

    /// <summary>Human-readable monitoring context at the start (probes, targets, protocols, intervals).</summary>
    public string? Context { get; init; }

    /// <summary>Pre-roll explicitly requested (zero = none). Only genuinely retained RAM history is ever copied.</summary>
    public TimeSpan PreRoll { get; init; }

    /// <summary>Protected sessions are never removed by retention.</summary>
    public bool Protected { get; init; }

    /// <summary>Counters filled by the store when listing.</summary>
    public long Measurements { get; init; }

    public long Events { get; init; }

    /// <summary>Items that could not be recorded (writer overload, storage error) — shown, never hidden.</summary>
    public long Lost { get; init; }

    /// <summary>m5: "local" (recorded here) or "imported" (from a .evapulse file).</summary>
    public string Origin { get; init; } = RecordingOrigin.Local;

    /// <summary>m5: imported sessions — the session id in the source file (the local id is always new).</summary>
    public Guid? SourceSessionId { get; init; }

    /// <summary>m5: imported sessions — the application that exported it.</summary>
    public string? SourceApp { get; init; }

    /// <summary>m5: imported sessions — when it was imported (retention age counts from here).</summary>
    public DateTimeOffset? ImportedUtc { get; init; }

    public bool IsImported => Origin == RecordingOrigin.Imported;

    public TimeSpan? Duration => EndUtc - StartUtc;
}

public static class RecordingOrigin
{
    public const string Local = "local";
    public const string Imported = "imported";
}

/// <summary>Anything written for a session. Ordered per session by the writer (FIFO).</summary>
public abstract record RecordingItem(Guid SessionId);

/// <summary>
/// One physical measurement as seen by one recording consumer. The physical identity (<see cref="ContextId"/>,
/// <see cref="Sequence"/>) is stored once; each session / consumer that saw it gets an attribution.
/// </summary>
/// <param name="SessionId">Recording session.</param>
/// <param name="Consumer">Recording consumer (e.g. "pulsator:&lt;instance&gt;:gateway").</param>
/// <param name="Probe">Probe label ("Gateway", "Upstream", "Internet").</param>
/// <param name="ContextId">Measurement context of the shared stream (Pulse Core).</param>
/// <param name="Sequence">Stream sequence number (unique within the context).</param>
/// <param name="SentUtc">Send time, UTC (derived from the monotonic send time when recorded).</param>
/// <param name="Target">Target actually probed (e.g. the discovered upstream hop).</param>
/// <param name="Protocol">"ICMP" or "DNS".</param>
/// <param name="Outcome">Measured outcome name (Success, Timeout, Unreachable, LocalError, …).</param>
/// <param name="RoundTripMs">Real round-trip time only when the probe answered; never 0 for a failure.</param>
/// <param name="PreRoll">Copied from RAM history at Record (explicit pre-roll), not observed after Record.</param>
public sealed record RecordedMeasurement(Guid SessionId, string Consumer, string Probe, Guid ContextId, long Sequence, DateTimeOffset SentUtc,
    string Target, string Protocol, string Outcome, double? RoundTripMs, bool PreRoll = false) : RecordingItem(SessionId);

/// <summary>Observation / status event (failure, recovery, link, Wi-Fi, configuration, pause / resume, sleep, …).</summary>
public sealed record RecordedEvent(Guid SessionId, DateTimeOffset AtUtc, string Kind, string Text, string? Probe = null, string? Detail = null,
    string? Evidence = null, string? Interface = null, string? Protocol = null, int Count = 0, bool PreRoll = false) : RecordingItem(SessionId);

/// <summary>Observed interface outage span; written again (upsert on its start) when it changes or ends.</summary>
public sealed record RecordedOutage(Guid SessionId, DateTimeOffset StartUtc, DateTimeOffset? EndUtc, string Kind, string EndKind, string? EndReason,
    bool StartObserved, string Interface, string Evidence) : RecordingItem(SessionId);

/// <summary>Control: open a session.</summary>
public sealed record RecordingBegin(RecordingSessionInfo Session) : RecordingItem(Session.Id);

/// <summary>Control: finalize a session.</summary>
public sealed record RecordingEnd(Guid SessionId, DateTimeOffset EndUtc, string Reason) : RecordingItem(SessionId);

/// <summary>Honest gap: items that could not be recorded between two times, with the reason.</summary>
public sealed record RecordingGap(Guid SessionId, DateTimeOffset FromUtc, DateTimeOffset ToUtc, long Items, string Reason) : RecordingItem(SessionId);

public static class RecordingSchema
{
    /// <summary>Current storage schema version (SQLite <c>user_version</c>). 2 (m5): session origin / provenance.</summary>
    public const int Version = 3;
}

/// <summary>Store health, polled by the UI (never blocks).</summary>
public enum RecordingStoreHealth
{
    /// <summary>Nothing opened yet: no file exists until the first Record.</summary>
    Idle,
    Ready,

    /// <summary>Working, but some items were not recorded (overload or a transient error): see the gap records.</summary>
    Degraded,

    /// <summary>Recording is disabled (unreadable / newer database, disk full, permission…). Monitoring continues.</summary>
    Failed,
}

public sealed record RecordingStoreStatus(RecordingStoreHealth Health, string Message, long Written, long Lost, int Pending, string? Location)
{
    public static RecordingStoreStatus Idle(string? location) => new(RecordingStoreHealth.Idle, "Not recording yet: no data file is created until Record.", 0, 0, 0, location);
}

/// <summary>
/// Retention defaults (documented): at most 512 MB of recordings, sessions older than 90 days and beyond the 500 newest
/// are removed when a recording starts or stops. An open (recording) session or a protected one is never removed;
/// retention only deletes rows in the recording database, never any other file.
/// </summary>
public sealed record RecordingRetention
{
    public long MaxBytes { get; init; } = 512L * 1024 * 1024;

    public TimeSpan MaxAge { get; init; } = TimeSpan.FromDays(90);

    public int MaxSessions { get; init; } = 500;
}

/// <summary>The application's single recording entry point (shared by every module instance).</summary>
public interface IRecordingStore
{
    RecordingStoreStatus Status { get; }

    /// <summary>Queues a session start. False when the store is failed or shutting down (nothing recorded).</summary>
    bool Begin(RecordingSessionInfo session);

    /// <summary>Non-blocking. False when the bounded queue is full (counted and turned into a gap) or the session is not open.</summary>
    bool Enqueue(RecordingItem item);

    /// <summary>Queues the session's finalization (never dropped).</summary>
    void End(Guid sessionId, DateTimeOffset endUtc, string reason);

    /// <summary>Sessions stored (newest first). Off the UI thread.</summary>
    Task<IReadOnlyList<RecordingSessionInfo>> ListSessionsAsync(CancellationToken cancellationToken = default);

    /// <summary>Waits (bounded) until everything queued so far is written. False on timeout.</summary>
    Task<bool> FlushAsync(TimeSpan timeout);

    /// <summary>Finalizes open sessions ("application closed"), writes what it can within the timeout, then stops.</summary>
    Task ShutdownAsync(TimeSpan timeout);
}

// ----- 6.5-m5: archive (read side) and maintenance (explicit metadata actions) ----------------------------------------

public enum RecordingSort
{
    NewestFirst,
    OldestFirst,
    Name,
    LongestFirst,
}

/// <summary>Session list query: text (name, interface, context), state, origin, sort, page.</summary>
public sealed record RecordingQuery
{
    public string? Text { get; init; }

    public RecordingSessionState? State { get; init; }

    public string? Origin { get; init; }

    public RecordingSort Sort { get; init; } = RecordingSort.NewestFirst;

    /// <summary>m5.1: one session only (reads of one session).</summary>
    public Guid? Id { get; init; }

    public int Offset { get; init; }

    public int Limit { get; init; } = 100;
}

/// <summary>One page of sessions and the total matching the query.</summary>
public sealed record RecordingPage(IReadOnlyList<RecordingSessionInfo> Sessions, int Total, int Offset)
{
    public static readonly RecordingPage Empty = new([], 0, 0);
}

/// <summary>
/// A session's stored content, read in one read transaction (a consistent snapshot, also while other sessions record).
/// Measurements are this session's attributions (probe, consumer, pre-roll), oldest first.
/// </summary>
public sealed record RecordedSessionData(RecordingSessionInfo Session, IReadOnlyList<RecordedMeasurement> Measurements, IReadOnlyList<RecordedEvent> Events,
    IReadOnlyList<RecordedOutage> Outages, IReadOnlyList<RecordingGap> Gaps, DateTimeOffset SnapshotUtc)
{
    /// <summary>More measurements exist than the review limit: the first <see cref="Measurements"/> are loaded, and it says so.</summary>
    public bool Truncated { get; init; }

    public long StoredMeasurements { get; init; }
}

/// <summary>Read-only access to the recordings (never creates or modifies the database).</summary>
public interface IRecordingArchive
{
    /// <summary>True when a recording database exists.</summary>
    bool Exists { get; }

    string? Location { get; }

    Task<RecordingPage> ListAsync(RecordingQuery query, CancellationToken cancellationToken = default);

    /// <summary>Null when the session does not exist (or no database). Bounded (first <paramref name="maxMeasurements"/>); the review no longer uses it (m5.1).</summary>
    Task<RecordedSessionData?> LoadAsync(Guid sessionId, int maxMeasurements, CancellationToken cancellationToken = default);

    /// <summary>m5.1: the session, its true first / last times, counts, outage rows and gaps (bounded). Null when absent.</summary>
    Task<RecordingOverview?> OverviewAsync(Guid sessionId, CancellationToken cancellationToken = default);

    /// <summary>m5.1: one time window (raw or reduced) with exact statistics, read from one snapshot. Null when absent.</summary>
    Task<RecordedWindow?> WindowAsync(Guid sessionId, RecordingWindowRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// m5.1: streams the session (or a range) to <paramref name="visitor"/> from one snapshot, off the caller's thread,
    /// cancellable; <paramref name="progress"/> reports 0–1 by time position. Null when absent.
    /// </summary>
    Task<RecordedCounts?> ReadAsync(Guid sessionId, RecordingRange? range, IRecordedSessionVisitor visitor, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Result of an explicit metadata action (rename, protect, delete, import).</summary>
public sealed record RecordingActionResult(bool Succeeded, string Message, Guid? SessionId = null)
{
    public static RecordingActionResult Ok(string message, Guid? id = null) => new(true, message, id);

    public static RecordingActionResult Refused(string message) => new(false, message);
}

/// <summary>Explicit actions, run in order on the shared writer (never concurrently with recording writes).</summary>
public interface IRecordingMaintenance
{
    Task<RecordingActionResult> RenameAsync(Guid sessionId, string name);

    Task<RecordingActionResult> SetProtectedAsync(Guid sessionId, bool isProtected);

    /// <summary>Completed (Finalized / Interrupted), unprotected sessions only; shared measurements stay for other sessions.</summary>
    Task<RecordingActionResult> DeleteAsync(Guid sessionId);

    /// <summary>Adds an imported session under a new local id and namespace (all or nothing).</summary>
    Task<RecordingActionResult> ImportAsync(PortableSession session, string? sourceApp);
}
