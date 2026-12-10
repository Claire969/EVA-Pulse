using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Models;
using EvaPulse.Core.Pulse;
using EvaPulse.Core.Statistics;

namespace EvaPulse.Core.Monitoring;

/// <summary>
/// One Classic-monitoring probe (Gateway, Internet or DNS) for one session, as a Pulse Core consumer.
/// </summary>
/// <remarks>
/// Phase 6.4: the runner no longer sends anything itself. For each resolved target it holds a lease on
/// <see cref="PulseCore"/> (consumer "classic:&lt;kind&gt;"); the core's shared stream applies the scheduling, deadline,
/// in-flight and suspend rules that used to live here. A target change ends the lease (its view is kept as the ended
/// context's statistics) and takes a new one; a forced change (resume from sleep) renews the stream's context first.
/// The runner keeps its Phase 1–5 contract: snapshots, chart samples, events and counters.
/// </remarks>
internal sealed class ProbeRunner
{
    /// <summary>Retained history for the chart, whatever the selected view (max 15 min).</summary>
    internal static readonly TimeSpan RetainedHistory = TimeSpan.FromMinutes(15);

    private readonly Lock _gate = new();
    private readonly PulseCore _core;
    private readonly IProbe _transport;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _statisticsWindow;
    private readonly IMonotonicClock _clock;
    private readonly Action<MonitoringEvent> _raise;
    private readonly List<Task> _drains = [];

    private PulseLease? _lease;
    private PulseConsumerView? _current;
    private PulseConsumerView? _lastEnded;
    private DateTimeOffset? _lastEndedAtUtc;
    private DateTimeOffset? _stoppedAtUtc;
    private ProbeTarget? _currentTarget;
    private ProbeIdleReason _idleReason = ProbeIdleReason.None;
    private int _contextsStarted;
    private bool _stopped;
    private PulseViewCounters _endedCounters = new(0, 0, 0, 0, 0, 0, false);

    public ProbeRunner(
        PulseCore core,
        IProbe transport,
        ProbeKind kind,
        TimeSpan interval,
        TimeSpan timeout,
        TimeSpan statisticsWindow,
        IMonotonicClock clock,
        Action<MonitoringEvent> raise,
        bool explicitAdapter = false)
    {
        _explicitAdapter = explicitAdapter;
        _core = core;
        _transport = transport;
        Kind = kind;
        _interval = interval;
        _timeout = timeout;
        _statisticsWindow = statisticsWindow;
        _clock = clock;
        _raise = raise;
    }

    /// <summary>6.5-m2: the user chose this adapter (not automatic): its requests use that interface or nothing.</summary>
    private readonly bool _explicitAdapter;

    public ProbeKind Kind { get; }

    /// <summary>Consumer id of this probe in Pulse Core.</summary>
    public string ConsumerId => "classic:" + Kind.ToString().ToLowerInvariant();

    /// <summary>Kept for the engine's lifecycle; leases start sending as soon as a target is applied.</summary>
    public void Start()
    {
    }

    /// <summary>
    /// Switches to the resolved target. Same target → no change. Different target, or no target, ends the current
    /// context (its in-flight requests count as cancelled, never as loss). Returns the events to raise.
    /// </summary>
    public IReadOnlyList<MonitoringEvent> ApplyTarget(ProbeTargetResolution resolution, bool forceNewContext)
    {
        var events = new List<MonitoringEvent>(2);
        lock (_gate)
        {
            if (_stopped)
            {
                return events;
            }

            if (!forceNewContext && _current is not null && resolution.Target == _currentTarget)
            {
                return events;
            }

            if (_current is null && resolution.Target is null && resolution.Reason == _idleReason)
            {
                return events;
            }

            if (_current is not null)
            {
                var ended = EndCurrentUnderLock(renewStream: forceNewContext);
                events.Add(new MonitoringEvent(
                    MonitoringEventKind.ContextEnded, _clock.UtcNow, Kind, ended.Context, resolution.Reason,
                    resolution.Target is null ? "Target unavailable" : "Network configuration changed"));
            }

            _idleReason = resolution.Reason;
            _currentTarget = resolution.Target;

            if (resolution.Target is { } target)
            {
                _lease = _core.Subscribe(SubscriptionFor(target));
                _current = _lease.View;
                _current.StreamEvent += OnStreamEvent;
                _contextsStarted++;
                events.Add(new MonitoringEvent(MonitoringEventKind.ContextStarted, _clock.UtcNow, Kind, _current.Context));
            }
            else
            {
                events.Add(new MonitoringEvent(MonitoringEventKind.ProbeIdle, _clock.UtcNow, Kind, IdleReason: resolution.Reason));
            }
        }

        return events;
    }

    private PulseSubscription SubscriptionFor(ProbeTarget target) => new()
    {
        ConsumerId = ConsumerId,
        ConsumerName = "Classic monitoring — " + Kind,
        Purpose = Kind switch
        {
            ProbeKind.Gateway => "Classic monitoring: default gateway",
            ProbeKind.Internet => "Classic monitoring: Internet target",
            _ => "Classic monitoring: DNS resolution",
        },
        Probe = new PulseProbeDefinition
        {
            Protocol = Kind.Protocol(),
            ContextKind = Kind,
            AdapterId = target.AdapterId,
            AdapterName = target.AdapterName,
            SourceAddress = target.SourceAddress,
            Target = target.Target,
            Timeout = _timeout,
            DnsQueryName = Kind == ProbeKind.Dns ? target.DnsQueryName : null,
            InterfaceBindingGuaranteed = target.InterfaceBindingGuaranteed,
            Transport = _transport,
        },
        Interval = _interval,
        StatisticsWindow = _statisticsWindow,
        // 6.5-m2: an explicitly chosen adapter is strict (route verified: that interface or nothing, never another NIC);
        // automatic selection stays automatic (follows the system route, labelled with the route check).
        Route = _explicitAdapter ? PulseRouteRequirement.InterfaceConstrained : PulseRouteRequirement.Automatic,
    };

    /// <summary>Releases the lease, waits until its stream (if it was the last consumer) has drained. Idempotent.</summary>
    public async Task StopAsync()
    {
        Task[] drains;
        lock (_gate)
        {
            _stopped = true;
            _stoppedAtUtc = _clock.UtcNow;
            if (_current is not null)
            {
                var view = _current;
                ReleaseUnderLock(renewStream: false);
                _current = view; // kept for the stopped snapshot (frozen)
            }

            drains = [.. _drains];
            _drains.Clear();
        }

        await Task.WhenAll(drains).ConfigureAwait(false);
    }

    public ProbeSnapshot GetSnapshot()
    {
        PulseConsumerView? view;
        bool stopped;
        bool fromEnded;
        DateTimeOffset? endedAt;
        int contexts;
        ProbeIdleReason idle;
        PulseViewCounters ended;
        bool live;
        lock (_gate)
        {
            live = !_stopped && _current is not null;
            view = _current ?? _lastEnded;
            fromEnded = !_stopped && _current is null && view is not null;
            endedAt = view is null ? null : fromEnded ? _lastEndedAtUtc : _stoppedAtUtc;
            stopped = _stopped;
            contexts = _contextsStarted;
            idle = _current is null ? _idleReason : ProbeIdleReason.None;
            ended = _endedCounters;
        }

        var counters = live ? view!.Counters : new PulseViewCounters(0, 0, 0, 0, 0, 0, false);
        return new ProbeSnapshot
        {
            Kind = Kind,
            Status = stopped ? ProbeRunStatus.Stopped : !live ? ProbeRunStatus.Idle : ProbeRunStatus.Active,
            IdleReason = stopped ? ProbeIdleReason.None : idle,
            Statistics = view?.GetStatistics(),
            StatisticsFromEndedContext = fromEnded,
            StatisticsEndedAtUtc = endedAt,
            ContextsStarted = contexts,
            MissedSlots = ended.MissedSlots + counters.MissedSlots,
            AbandonedAttempts = ended.AbandonedAttempts + counters.AbandonedAttempts,
            AbandonedStillRunning = counters.AbandonedStillRunning,
            SendingSuspended = counters.SendingSuspended,
            ProbeExceptions = ended.TransportExceptions + counters.TransportExceptions,
            SuspendedAttempts = ended.SuspendedAttempts + counters.SuspendedAttempts,
            Route = live ? view!.Route.Verdict : RouteVerdict.NotChecked,
        };
    }

    /// <summary>
    /// Finalized samples of the current (or last) context. If <paramref name="contextId"/> is not that context,
    /// every retained sample is returned so the caller can start a new chart segment.
    /// </summary>
    public SampleBatch GetSamplesAfter(Guid? contextId, long afterSequence)
    {
        PulseConsumerView? view;
        lock (_gate)
        {
            view = _current ?? _lastEnded;
        }

        return view?.GetSamplesAfter(contextId, afterSequence) ?? SampleBatch.Empty;
    }

    private void OnStreamEvent(object? sender, PulseStreamEvent e)
    {
        if (e.Kind == PulseStreamEventKind.ScheduleGap)
        {
            // Typically the computer resumed from sleep. Skipped slots are not loss.
            _raise(new MonitoringEvent(MonitoringEventKind.ScheduleGap, e.AtUtc, Kind, Duration: e.Duration, Count: e.Count));
        }
        else if (e.Kind == PulseStreamEventKind.RouteChanged && e.Route is { } route && sender is PulseConsumerView view && ReferenceEquals(view, Volatile.Read(ref _current)))
        {
            _raise(new MonitoringEvent(MonitoringEventKind.RouteChanged, e.AtUtc, Kind, view.Context, Detail: route.Verdict.ToString()));
        }
    }

    /// <summary>Ends the current context. Caller holds the lock.</summary>
    private PulseConsumerView EndCurrentUnderLock(bool renewStream)
    {
        var ended = _current!;
        ReleaseUnderLock(renewStream);
        _currentTarget = null;
        _lastEnded = ended;
        _lastEndedAtUtc = _clock.UtcNow;
        return ended;
    }

    private void ReleaseUnderLock(bool renewStream)
    {
        if (_current is { } view)
        {
            view.StreamEvent -= OnStreamEvent;
            var counters = view.Counters;
            _endedCounters = new PulseViewCounters(
                _endedCounters.MissedSlots + counters.MissedSlots,
                _endedCounters.AbandonedAttempts + counters.AbandonedAttempts,
                _endedCounters.TransportExceptions + counters.TransportExceptions,
                _endedCounters.SuspendedAttempts + counters.SuspendedAttempts,
                _endedCounters.RouteRefusals + counters.RouteRefusals,
                0,
                false);
        }

        if (_lease is { } lease)
        {
            if (renewStream)
            {
                lease.RenewContext(); // after a resume: what was measured before the sleep is history for every consumer
            }

            _drains.RemoveAll(static t => t.IsCompleted);
            _drains.Add(lease.ReleaseAsync());
        }

        _lease = null;
        _current = null;
    }
}
