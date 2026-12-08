using System.Globalization;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Collections;
using EvaPulse.Core.Diagnostics;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;

namespace EvaPulse.Core.Events;

/// <summary>What an event is about.</summary>
public enum EventCategory
{
    Application,
    Monitoring,
    Network,
    Gateway,
    Internet,
    Dns,
    Diagnosis,
    System,
    Settings,
}

/// <summary>One line of the event log.</summary>
/// <param name="Id">Increasing identifier.</param>
/// <param name="FirstOccurrenceUtc">When it happened (first time).</param>
/// <param name="LastOccurrenceUtc">When it last happened, if it repeated.</param>
/// <param name="Severity">Information, Success, Warning or Error.</param>
/// <param name="Category">What it is about.</param>
/// <param name="Message">English text shown to the user.</param>
/// <param name="Count">How many times it happened (repeats are grouped instead of flooding the log).</param>
public sealed record EventLogEntry(
    long Id,
    DateTimeOffset FirstOccurrenceUtc,
    DateTimeOffset LastOccurrenceUtc,
    Severity Severity,
    EventCategory Category,
    string Message,
    int Count)
{
    /// <summary>Timestamp in the computer's local time zone, for display.</summary>
    public DateTimeOffset LocalTime => FirstOccurrenceUtc.ToLocalTime();
}

/// <summary>Event log limits.</summary>
public sealed record EventLogOptions
{
    /// <summary>Maximum entries kept in memory; the oldest are dropped first.</summary>
    public int Capacity { get; init; } = 500;

    /// <summary>
    /// Identical events arriving this close together, with nothing else in between, are one
    /// occurrence (for example "Network disconnected" reported by all three probes at once).
    /// </summary>
    public TimeSpan CoalesceWindow { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>An identical event within this window increments the count of the existing line instead of adding one.</summary>
    public TimeSpan RepeatWindow { get; init; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// Timestamped, thread-safe, bounded log of network state transitions.
/// </summary>
/// <remarks>
/// It records <b>transitions</b>, never individual failed requests, so an outage produces a few
/// lines, not thousands. Three anti-flood rules:
/// <list type="number">
/// <item>Coalescing: the same event repeated immediately (within 2 s, nothing in between) is one occurrence.</item>
/// <item>Grouping: the same event again within 60 s increments the count of the existing line ("×3").</item>
/// <item>Bounding: at most <see cref="EventLogOptions.Capacity"/> lines; the oldest are dropped.</item>
/// </list>
/// Feed it with <see cref="Record(MonitoringEvent)"/> (engine events) and
/// <see cref="ObserveDiagnosis"/> (each new diagnostic report, e.g. every UI refresh).
/// </remarks>
public sealed class EventLogService
{
    /// <summary>Schedule-gap events from the three probes are reported a few milliseconds apart.</summary>
    private static readonly TimeSpan ScheduleGapCoalesceWindow = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private readonly IMonotonicClock _clock;
    private readonly EventLogOptions _options;
    private readonly RingBuffer<Slot> _entries;
    private readonly Dictionary<ProbeKind, ProbeHealth> _lastHealth = [];
    private readonly Dictionary<ProbeKind, string> _routeWarned = []; // Phase 6.4.1: warned route verdict per probe

    private long _nextId = 1;
    private long _dropped;
    private long _version;
    private bool _disconnected;
    private NetworkDiagnosis? _lastDiagnosis;

    public EventLogService(IMonotonicClock clock, EventLogOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        _options = options ?? new EventLogOptions();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.Capacity);
        _entries = new RingBuffer<Slot>(_options.Capacity);
    }

    /// <summary>Raised after the log changed. May be raised on any thread.</summary>
    public event EventHandler? Changed;

    /// <summary>Increases on every change; lets a UI refresh only when needed.</summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>Lines dropped because the log was full.</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    /// <summary>All lines, oldest first.</summary>
    public IReadOnlyList<EventLogEntry> GetEntries()
    {
        lock (_gate)
        {
            var result = new EventLogEntry[_entries.Count];
            for (var i = 0; i < result.Length; i++)
            {
                result[i] = _entries[i].Entry;
            }

            return result;
        }
    }

    // ----- Direct entries ----------------------------------------------------------------------------

    public void Add(Severity severity, EventCategory category, string message) =>
        Add(severity, category, message, key: null, coalesceWindow: null);

    public void RecordApplicationStarted() =>
        Add(Severity.Information, EventCategory.Application, "Application started");

    public void RecordSettingsChanged(string? summary = null) =>
        Add(Severity.Information, EventCategory.Settings, string.IsNullOrWhiteSpace(summary) ? "Settings changed" : $"Settings changed: {summary}");

    public void RecordAdapterChanged(string adapterName) =>
        Add(Severity.Information, EventCategory.Network, $"Network adapter changed to {adapterName}");

    // ----- Engine events ------------------------------------------------------------------------------

    /// <summary>Translates a <see cref="MonitoringEvent"/> into log lines.</summary>
    public void Record(MonitoringEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        switch (e.Kind)
        {
            case MonitoringEventKind.SessionStarted:
                Add(Severity.Information, EventCategory.Monitoring, "Monitoring started");
                break;

            case MonitoringEventKind.SessionStopped:
                Add(Severity.Information, EventCategory.Monitoring, "Monitoring stopped");
                lock (_gate)
                {
                    _lastHealth.Clear();
                    _lastDiagnosis = null;
                }

                break;

            case MonitoringEventKind.ContextStarted when e.Context is not null:
                bool reconnected;
                lock (_gate)
                {
                    reconnected = _disconnected;
                    _disconnected = false;
                    _routeWarned.Remove(e.Context.Kind); // a new context: its route is reported afresh
                }

                if (reconnected)
                {
                    Add(Severity.Success, EventCategory.Network, "Network reconnected");
                }

                var context = e.Context;
                var via = context.SourceAddress is null
                    ? $"via {context.AdapterName}"
                    : $"via {context.AdapterName} ({context.SourceAddress})";
                var target = context.Kind == ProbeKind.Dns
                    ? $"{context.Target} (query {context.DnsQueryName})"
                    : context.Target;
                if (context.InterfaceBindingGuaranteed)
                {
                    Add(Severity.Information, CategoryOf(context.Kind), $"{Name(context.Kind)} probe: {target} {via}");
                }
                else
                {
                    // Phase 6.4.1 (design decision): the routine caveat is Information; a real route problem is a Warning
                    // raised on its transition (RouteChanged below).
                    Add(Severity.Information, CategoryOf(context.Kind),
                        $"{Name(context.Kind)} probe: {target} {via} — routing through this adapter is not guaranteed (route checked before each request)");
                }

                break;

            case MonitoringEventKind.ContextEnded when e.IdleReason == ProbeIdleReason.NetworkDisconnected:
            case MonitoringEventKind.ProbeIdle when e.IdleReason == ProbeIdleReason.NetworkDisconnected:
                lock (_gate)
                {
                    _disconnected = true;
                }

                Add(Severity.Error, EventCategory.Network, "Network disconnected — probes paused, nothing counted as packet loss");
                break;

            case MonitoringEventKind.ContextEnded when e.IdleReason == ProbeIdleReason.None:
                Add(Severity.Information, EventCategory.Network, "Network configuration changed");
                break;

            case MonitoringEventKind.ContextEnded:
            case MonitoringEventKind.ProbeIdle:
                if (e.Probe is { } probe && e.IdleReason != ProbeIdleReason.None)
                {
                    Add(Severity.Warning, CategoryOf(probe), $"{Name(probe)} probe paused: {ProbeAssessor.IdleText(e.IdleReason)}");
                }

                break;

            case MonitoringEventKind.ScheduleGap:
                // Neutral wording: a timing gap alone does not prove that Windows resumed (design review).
                var pause = e.Duration ?? TimeSpan.Zero;
                Add(Severity.Warning, EventCategory.System,
                    $"Monitoring was paused for {FormatDuration(pause)} (scheduling gap). Missed requests are not counted as packet loss.",
                    key: "system:schedule-gap", coalesceWindow: ScheduleGapCoalesceWindow);
                break;

            case MonitoringEventKind.RouteChanged when e.Probe is { } routed:
                RecordRouteChange(routed, e.Detail, e.Context);
                break;

            case MonitoringEventKind.SystemSuspending:
                Add(Severity.Information, EventCategory.System, "Windows is going to sleep — monitoring pauses");
                break;

            case MonitoringEventKind.SystemResumed:
                Add(Severity.Information, EventCategory.System, "Windows resumed from sleep — probes restarted with fresh statistics");
                break;
        }
    }

    /// <summary>
    /// Phase 6.4.1: Warning once when a probe's route check turns to Mismatch / Unavailable (deduplicated until it
    /// recovers or the context changes), Information when it recovers. Routine NotChecked / Matched logs nothing.
    /// </summary>
    private void RecordRouteChange(ProbeKind probe, string? verdict, MonitoringContext? context)
    {
        var adapter = context?.AdapterName ?? "the selected adapter";
        string? warned;
        lock (_gate)
        {
            _routeWarned.TryGetValue(probe, out warned);
        }

        if (verdict is "Mismatch" or "Unavailable")
        {
            if (warned is not null)
            {
                return; // still a route problem: already reported
            }

            lock (_gate)
            {
                _routeWarned[probe] = verdict;
            }

            Add(Severity.Warning, CategoryOf(probe), verdict == "Mismatch"
                ? $"{Name(probe)} probe: Windows routes these requests through another adapter, not {adapter} — results may not reflect it"
                : $"{Name(probe)} probe: the route from {adapter} could not be verified — results may not reflect it");
            return;
        }

        if (warned is not null && verdict == "Matched")
        {
            lock (_gate)
            {
                _routeWarned.Remove(probe);
            }

            Add(Severity.Information, CategoryOf(probe), $"{Name(probe)} probe: route check matches {adapter} again");
        }
    }

    // ----- Diagnostic transitions ---------------------------------------------------------------------

    /// <summary>
    /// Compares a diagnostic report with the previous one and logs what changed:
    /// probe failures and recoveries, degradation, local errors and the overall diagnosis.
    /// Calling it repeatedly with an unchanged situation logs nothing.
    /// </summary>
    public void ObserveDiagnosis(DiagnosticReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var lines = new List<(Severity Severity, EventCategory Category, string Message)>();
        lock (_gate)
        {
            foreach (var (kind, assessment) in report.Probes)
            {
                var now = assessment.Health;
                var hadPrevious = _lastHealth.TryGetValue(kind, out var before);
                _lastHealth[kind] = now;
                if (hadPrevious && before != now)
                {
                    var line = DescribeTransition(kind, before, assessment);
                    if (line is { } l)
                    {
                        lines.Add(l);
                    }
                }
                else if (!hadPrevious && IsProblem(now))
                {
                    var line = DescribeTransition(kind, ProbeHealth.WaitingForData, assessment);
                    if (line is { } l)
                    {
                        lines.Add(l);
                    }
                }
            }

            var previous = _lastDiagnosis;
            _lastDiagnosis = report.Diagnosis;
            if (previous != report.Diagnosis && IsLoggedDiagnosis(report.Diagnosis))
            {
                // First "operational" of a session is information; returning to operational after a problem is a success.
                var firstOperational = report.Diagnosis == NetworkDiagnosis.Operational
                    && (previous is null || previous == NetworkDiagnosis.CollectingData);
                var severity = firstOperational ? Severity.Information : report.Severity;
                lines.Add((severity, EventCategory.Diagnosis, report.Headline));
            }
        }

        foreach (var (severity, category, message) in lines)
        {
            Add(severity, category, message);
        }
    }

    private static (Severity, EventCategory, string)? DescribeTransition(ProbeKind kind, ProbeHealth before, ProbeAssessment now)
    {
        var category = CategoryOf(kind);
        var name = Name(kind);
        var wasFailing = before is ProbeHealth.NotResponding or ProbeHealth.DnsResolutionFailing or ProbeHealth.LocalProbeError;

        switch (now.Health)
        {
            case ProbeHealth.NotResponding:
                return kind == ProbeKind.Dns
                    ? (Severity.Error, category, $"DNS failure detected: the server does not respond ({now.Summary})")
                    : (Severity.Error, category, $"{name} probe failure detected: {now.Summary}");

            case ProbeHealth.DnsResolutionFailing:
                return (Severity.Warning, category, $"DNS failure detected: {now.Summary}");

            case ProbeHealth.LocalProbeError:
                return (Severity.Error, category, $"{name} probe error on this computer: {now.Summary}");

            case ProbeHealth.Degraded:
                return (Severity.Warning, category, $"{name} degraded: {now.Summary}");

            case ProbeHealth.Responding when wasFailing:
                return before == ProbeHealth.LocalProbeError
                    ? (Severity.Success, category, $"{name} probe can send requests again")
                    : kind == ProbeKind.Dns
                        ? (Severity.Success, category, "DNS resolution restored")
                        : (Severity.Success, category, $"{name} connectivity restored");

            case ProbeHealth.Responding when before == ProbeHealth.Degraded:
                return (Severity.Success, category, $"{name} back to normal");

            default:
                // Disabled / Stopped / Idle / WaitingForData are logged from engine events.
                return null;
        }
    }

    private static bool IsProblem(ProbeHealth health) =>
        health is ProbeHealth.NotResponding or ProbeHealth.DnsResolutionFailing or ProbeHealth.LocalProbeError or ProbeHealth.Degraded;

    /// <summary>Stopped, disconnected and collecting data are already logged from engine events; degradation per probe.</summary>
    private static bool IsLoggedDiagnosis(NetworkDiagnosis diagnosis) => diagnosis is
        NetworkDiagnosis.Operational
        or NetworkDiagnosis.PossibleLocalNetworkIssue
        or NetworkDiagnosis.PossibleInternetIssue
        or NetworkDiagnosis.PossibleConnectivityIssue
        or NetworkDiagnosis.PossibleDnsIssue
        or NetworkDiagnosis.PossibleIcmpFiltering
        or NetworkDiagnosis.GatewayIcmpUnavailable;

    // ----- Core -------------------------------------------------------------------------------------------

    private void Add(Severity severity, EventCategory category, string message, string? key, TimeSpan? coalesceWindow)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        key ??= $"{category}:{message}";
        var now = _clock.Elapsed;
        var nowUtc = _clock.UtcNow;

        lock (_gate)
        {
            if (!TryCoalesce(key, now, coalesceWindow ?? _options.CoalesceWindow)
                && !TryGroupWithRecent(key, now, nowUtc))
            {
                // A new line; the oldest is dropped when the log is full.
                var added = new EventLogEntry(_nextId++, nowUtc, nowUtc, severity, category, message, 1);
                if (_entries.Add(new Slot(added, key, now)))
                {
                    Interlocked.Increment(ref _dropped);
                }
            }

            Interlocked.Increment(ref _version);
        }

        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception)
        {
            // A faulty subscriber must not break logging.
        }
    }

    /// <summary>Rule 1: the newest line is the same event, seconds ago, with nothing in between → same occurrence.</summary>
    private bool TryCoalesce(string key, TimeSpan now, TimeSpan window)
    {
        if (_entries.Count == 0)
        {
            return false;
        }

        var newest = _entries.Newest;
        if (newest.Key != key || now - newest.LastSeen > window)
        {
            return false;
        }

        _entries.ReplaceAt(_entries.Count - 1, newest with { LastSeen = now });
        return true;
    }

    /// <summary>Rule 2: the same event happened within the repeat window → increment that line's count.</summary>
    private bool TryGroupWithRecent(string key, TimeSpan now, DateTimeOffset nowUtc)
    {
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            var slot = _entries[i];
            if (now - slot.LastSeen > _options.RepeatWindow)
            {
                return false; // lines are in time order: nothing older can match
            }

            if (slot.Key == key)
            {
                var entry = slot.Entry with { Count = slot.Entry.Count + 1, LastOccurrenceUtc = nowUtc };
                _entries.ReplaceAt(i, slot with { Entry = entry, LastSeen = now });
                return true;
            }
        }

        return false;
    }

    private static EventCategory CategoryOf(ProbeKind kind) => kind switch
    {
        ProbeKind.Gateway => EventCategory.Gateway,
        ProbeKind.Internet => EventCategory.Internet,
        _ => EventCategory.Dns,
    };

    private static string Name(ProbeKind kind) => kind switch
    {
        ProbeKind.Gateway => "Gateway",
        ProbeKind.Internet => "Internet",
        _ => "DNS",
    };

    internal static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.FromMinutes(1))
        {
            return duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";
        }

        if (duration < TimeSpan.FromHours(1))
        {
            return $"{(int)duration.TotalMinutes} min {duration.Seconds} s";
        }

        return $"{(int)duration.TotalHours} h {duration.Minutes} min";
    }

    /// <summary>Internal storage for one log line, with the data needed for coalescing and grouping.</summary>
    /// <param name="Entry">The public log line.</param>
    /// <param name="Key">Deduplication key: identical events share the same key.</param>
    /// <param name="LastSeen">Monotonic time of the last occurrence (windows are measured on the monotonic clock).</param>
    private readonly record struct Slot(EventLogEntry Entry, string Key, TimeSpan LastSeen);
}
