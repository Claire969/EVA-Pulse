using System.Collections.ObjectModel;
using System.Globalization;
using EvaPulse.Core.Models;
using EvaPulse.Core.Pulse;

namespace EvaPulse.Presentation.Probes;

/// <summary>
/// Phase 6.4.1: what the latest state of a stream looks like (text and icon shape carry it too, never colour alone).
/// Ok = successful response, Failed = timeout / failure, Warning = route unavailable / waiting, Suspended = suspended or
/// paused, Idle = nothing yet.
/// </summary>
public enum ProbeResultKind
{
    Idle,
    Ok,
    Failed,
    Warning,
    Suspended,
}

/// <summary>Engine state shown by the Dock icon's dot (engine, never target health).</summary>
public enum ProbeEngineKind
{
    /// <summary>No requested work: normal.</summary>
    Idle,

    /// <summary>Streams are running.</summary>
    Active,

    /// <summary>Globally paused (explicit).</summary>
    Paused,

    /// <summary>A stream or the scheduler is faulted (engine problem, not a target timeout).</summary>
    Fault,
}

/// <summary>
/// One subscriber of a shared stream (Probe Manager detail). Consumer samples are attributions of the stream's shared
/// sends, never individual packets.
/// </summary>
public sealed class ProbeConsumerRow : ObservableObject
{
    private PulseConsumerSnapshot _snapshot;

    internal ProbeConsumerRow(PulseConsumerSnapshot snapshot, Action<ProbeConsumerRow> togglePause)
    {
        _snapshot = snapshot;
        TogglePauseCommand = new RelayCommand(() => togglePause(this));
    }

    public string ConsumerId => _snapshot.ConsumerId;

    public string Name => _snapshot.Name;

    public string Purpose => _snapshot.Purpose;

    public string RequestedInterval => "every " + ProbeText.Interval(_snapshot.RequestedInterval);

    public string Policy => _snapshot.CadencePolicy == PulseCadencePolicy.FirstPerInterval
        ? "one sample per own interval"
        : "every shared send";

    public string RouteRequirement => _snapshot.Route == PulseRouteRequirement.InterfaceConstrained
        ? "this interface only (refused otherwise)"
        : "system route (labelled)";

    public bool IsPaused => _snapshot.IsPaused;

    public PulseConsumerState State => _snapshot.State;

    public string StateText => _snapshot.State switch
    {
        PulseConsumerState.Active => "receiving",
        PulseConsumerState.Paused => "paused (this consumer)",
        PulseConsumerState.Waiting => "waiting (stream suspended or global pause)",
        PulseConsumerState.RouteMismatch => "route mismatch: nothing attributed",
        PulseConsumerState.RouteUnavailable => "route unavailable: nothing attributed",
        _ => "released",
    };

    public string Samples => string.Create(CultureInfo.InvariantCulture,
        $"{_snapshot.Samples} samples · {_snapshot.Excluded} not attributed");

    public string LastResult => ProbeText.Result(_snapshot.LastOutcome, _snapshot.LastRoundTrip);

    public string PauseLabel => IsPaused ? "Resume consumer" : "Pause consumer";

    public RelayCommand TogglePauseCommand { get; }

    internal void Update(PulseConsumerSnapshot snapshot)
    {
        if (snapshot == _snapshot)
        {
            return;
        }

        _snapshot = snapshot;
        OnPropertyChanged(string.Empty); // every derived text
    }
}

/// <summary>
/// One actual shared stream (one row per physical stream, never per consumer). Identity is the engine's stream id; the
/// row object is kept while the stream exists, so selection and position survive updates.
/// </summary>
public sealed class ProbeStreamRow : ObservableObject
{
    private PulseStreamSnapshot _snapshot;
    private TimeSpan _now;
    private long _emissions;
    private bool _recentlyActive;

    internal ProbeStreamRow(PulseStreamSnapshot snapshot, long order, Action<ProbeStreamRow> toggleSuspend, Action<ProbeConsumerRow> toggleConsumer)
    {
        _snapshot = snapshot;
        Order = order;
        _toggleConsumer = toggleConsumer;
        ToggleSuspendCommand = new RelayCommand(() => toggleSuspend(this));
        foreach (var consumer in snapshot.Consumers)
        {
            Consumers.Add(new ProbeConsumerRow(consumer, toggleConsumer));
        }
    }

    private readonly Action<ProbeConsumerRow> _toggleConsumer;

    /// <summary>Stable identity (engine stream id).</summary>
    public string StreamId => _snapshot.StreamId;

    /// <summary>First-seen order (stable row ordering under updates).</summary>
    public long Order { get; }

    public PulseStreamSnapshot Snapshot => _snapshot;

    public string Protocol => _snapshot.Protocol == ProbeProtocol.Dns ? "DNS" : "ICMP";

    public string Target => _snapshot.Protocol == ProbeProtocol.Dns
        ? $"{_snapshot.DnsQueryName} @ {_snapshot.Target}"
        : _snapshot.Target;

    public string Interface => _snapshot.AdapterName;

    public string Source => _snapshot.SourceAddress ?? "—";

    public string Interval => _snapshot.EffectiveInterval is { } every ? "every " + ProbeText.Interval(every) : "not sending";

    public string Timeout => "timeout " + ProbeText.Interval(_snapshot.Timeout);

    public int ConsumerCount => _snapshot.Consumers.Count;

    public string ConsumerText => ConsumerCount == 1 ? "1 consumer" : $"{ConsumerCount} consumers";

    public bool IsSuspended => _snapshot.IsSuspended;

    public PulseStreamState State => _snapshot.State;

    public string StateText => _snapshot.State switch
    {
        PulseStreamState.Active => "active",
        PulseStreamState.Waiting => "waiting (every consumer paused)",
        PulseStreamState.Suspended => "suspended",
        PulseStreamState.Paused => "paused (global)",
        PulseStreamState.RouteRefused => "route refused: nothing sent",
        _ => "faulted (transport not returning)",
    };

    /// <summary>Route verdict and binding level (route check ≠ capture; pinning = DNS socket bound).</summary>
    public string Route => (_snapshot.Route.Verdict switch
    {
        RouteVerdict.Matched => "route check matches",
        RouteVerdict.Mismatch => "route mismatch (another interface)",
        RouteVerdict.Unavailable => "route unavailable",
        _ => "route not checked",
    }) + (_snapshot.InterfacePinned ? " · socket bound to interface" : string.Empty);

    public string LastResult => _snapshot.State switch
    {
        PulseStreamState.Suspended => "suspended",
        PulseStreamState.Paused => "paused",
        PulseStreamState.Waiting => "waiting",
        PulseStreamState.RouteRefused => "route unavailable",
        _ => _snapshot.LastOutcome is null ? "waiting for the first result" : ProbeText.Result(_snapshot.LastOutcome, _snapshot.LastRoundTrip),
    };

    /// <summary>
    /// When this stream last dispatched (engine monotonic clock), with explicit staleness: older than two intervals plus
    /// the timeout while it should be sending.
    /// </summary>
    public string LastResultAge => ProbeText.Age(_snapshot.LastDispatchAt, _now,
        _snapshot.EffectiveInterval is { } every ? every + every + _snapshot.Timeout : null);

    public ProbeResultKind ResultKind => _snapshot.State switch
    {
        PulseStreamState.Suspended or PulseStreamState.Paused or PulseStreamState.Waiting => ProbeResultKind.Suspended,
        PulseStreamState.RouteRefused or PulseStreamState.Faulted => ProbeResultKind.Warning,
        _ => _snapshot.LastOutcome switch
        {
            null => ProbeResultKind.Idle,
            ProbeOutcome.Success => ProbeResultKind.Ok,
            _ => ProbeResultKind.Failed,
        },
    };

    /// <summary>Real transport dispatches (attempted operations; not a packet count).</summary>
    public string Counters => string.Create(CultureInfo.InvariantCulture,
        $"{_snapshot.Dispatches} dispatches · {_snapshot.Sent} registered · {_snapshot.Skipped} skipped · {_snapshot.RouteRefusals} route-refused");

    public string SuspendLabel => IsSuspended
        ? "Resume this stream"
        : ConsumerCount > 1 ? $"Suspend this stream ({ConsumerCount} consumers)" : "Suspend this stream (1 consumer)";

    public RelayCommand ToggleSuspendCommand { get; }

    public ObservableCollection<ProbeConsumerRow> Consumers { get; } = [];

    /// <summary>
    /// Phase 6.4.1 constellation: increases by one per refresh in which this stream really dispatched (coalesced: a
    /// fast stream glows at most once per refresh). The view starts a brief halo on each change after it is loaded.
    /// </summary>
    public long Emissions => _emissions;

    /// <summary>Static activity cue (animations off): dispatched within the last ~1.5 s.</summary>
    public bool IsRecentlyActive => _recentlyActive;

    /// <summary>Accessible summary (no colour-only meaning).</summary>
    public string AccessibleName => $"{Protocol} {Target} via {Interface}: {StateText}, {LastResult}, {ConsumerText}";

    internal void Update(PulseStreamSnapshot snapshot, TimeSpan now, bool emitted)
    {
        var changed = snapshot != _snapshot;
        _snapshot = snapshot;
        _now = now;
        if (emitted)
        {
            _emissions++;
            OnPropertyChanged(nameof(Emissions));
        }

        var recent = snapshot.LastDispatchAt is { } last && now - last <= ProbeMonitorViewModel.RecentActivity
                                                         && snapshot.State == PulseStreamState.Active;
        if (recent != _recentlyActive)
        {
            _recentlyActive = recent;
            OnPropertyChanged(nameof(IsRecentlyActive));
        }

        if (changed)
        {
            SyncConsumers(snapshot.Consumers);
            foreach (var name in Derived)
            {
                OnPropertyChanged(name);
            }
        }
        else
        {
            OnPropertyChanged(nameof(LastResultAge));
        }
    }

    private static readonly string[] Derived =
    [
        nameof(Snapshot), nameof(Protocol), nameof(Target), nameof(Interface), nameof(Source), nameof(Interval), nameof(Timeout),
        nameof(ConsumerCount), nameof(ConsumerText), nameof(IsSuspended), nameof(State), nameof(StateText), nameof(Route),
        nameof(LastResult), nameof(LastResultAge), nameof(ResultKind), nameof(Counters), nameof(SuspendLabel), nameof(AccessibleName),
    ];

    private void SyncConsumers(IReadOnlyList<PulseConsumerSnapshot> consumers)
    {
        for (var i = Consumers.Count - 1; i >= 0; i--)
        {
            if (!consumers.Any(c => c.ConsumerId == Consumers[i].ConsumerId))
            {
                Consumers.RemoveAt(i); // released: never shown as a fictional stopped consumer
            }
        }

        foreach (var consumer in consumers)
        {
            if (Consumers.FirstOrDefault(c => c.ConsumerId == consumer.ConsumerId) is { } row)
            {
                row.Update(consumer);
            }
            else
            {
                Consumers.Add(new ProbeConsumerRow(consumer, _toggleConsumer));
            }
        }
    }
}

/// <summary>Formatting shared by the Probe Launcher and the Probe Manager (English UI).</summary>
public static class ProbeText
{
    public static string Interval(TimeSpan value) => value.TotalSeconds >= 1
        ? (value.TotalSeconds % 1 == 0
            ? value.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + " s"
            : value.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " s")
        : value.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms";

    /// <summary>A result as text: a successful response is never inferred from a dispatch.</summary>
    public static string Result(ProbeOutcome? outcome, TimeSpan? roundTrip) => outcome switch
    {
        null => "no result yet",
        ProbeOutcome.Success when roundTrip is { } rtt => rtt.TotalMilliseconds.ToString(rtt.TotalMilliseconds < 10 ? "0.0" : "0", CultureInfo.InvariantCulture) + " ms",
        ProbeOutcome.Success => "reply",
        ProbeOutcome.Timeout => "timeout",
        ProbeOutcome.LocalError => "local error (not network loss)",
        ProbeOutcome.Cancelled => "cancelled",
        { } other => other.ToString(),
    };

    /// <summary>"last dispatch …" with "(stale)" when older than <paramref name="staleAfter"/> (null: not expected to send).</summary>
    public static string Age(TimeSpan? at, TimeSpan now, TimeSpan? staleAfter)
    {
        if (at is not { } when)
        {
            return "no dispatch yet";
        }

        var age = now - when;
        var text = age < TimeSpan.FromSeconds(1) ? "last dispatch just now"
            : age < TimeSpan.FromMinutes(2) ? string.Create(CultureInfo.InvariantCulture, $"last dispatch {age.TotalSeconds:0} s ago")
            : string.Create(CultureInfo.InvariantCulture, $"last dispatch {age.TotalMinutes:0} min ago");
        return staleAfter is { } limit && age > limit ? text + " (stale)" : text;
    }
}
