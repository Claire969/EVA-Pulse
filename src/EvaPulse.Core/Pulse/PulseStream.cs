using System.Collections.Concurrent;
using System.Net;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Statistics;

namespace EvaPulse.Core.Pulse;

/// <summary>Identity of a stream: every field that changes what goes on the wire or how it is measured.</summary>
internal sealed record PulseStreamKey(
    IProbe Transport,
    ProbeProtocol Protocol,
    string AdapterId,
    string? Source,
    string Target,
    long TimeoutTicks,
    string? DnsQueryName,
    bool InterfacePinned)
{
    public static PulseStreamKey Of(PulseProbeDefinition definition, IProbe transport) => new(
        transport,
        definition.Protocol,
        definition.AdapterId.Trim().ToUpperInvariant(),
        definition.SourceAddress?.ToString(),
        definition.Target.Trim(),
        definition.Timeout.Ticks,
        definition.DnsQueryName?.Trim().TrimEnd('.').ToLowerInvariant(),
        false);

    /// <summary>
    /// Phase 6.4 review: a DNS stream whose sockets are pinned to the interface (<c>IP_UNICAST_IF</c>) is a different
    /// wire behaviour from an unpinned one, so constrained DNS consumers never share with automatic ones (no history
    /// mixing when a consumer joins). ICMP is unaffected (the transport has no interface binding), so constrained and
    /// automatic ICMP consumers still share; each constrained view rejects sends whose route check failed.
    /// </summary>
    public static PulseStreamKey Of(PulseSubscription subscription, IProbe transport) => Of(subscription.Probe, transport) with
    {
        InterfacePinned = subscription.Probe.Protocol == ProbeProtocol.Dns && subscription.Route == PulseRouteRequirement.InterfaceConstrained,
    };

    public bool Equals(PulseStreamKey? other) =>
        other is not null && ReferenceEquals(Transport, other.Transport) && Protocol == other.Protocol && AdapterId == other.AdapterId
        && Source == other.Source && Target == other.Target && TimeoutTicks == other.TimeoutTicks && DnsQueryName == other.DnsQueryName
        && InterfacePinned == other.InterfacePinned;

    public override int GetHashCode() =>
        HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Transport), Protocol, AdapterId, Source, Target, TimeoutTicks, DnsQueryName, InterfacePinned);
}

/// <summary>
/// One shared measurement stream: one schedule, one in-flight policy, one bounded raw history per measurement context,
/// any number of consumer views. Port of the Phase 1–5 <c>ProbeRunner</c> sending rules (drift-free schedule, hard
/// deadline, abandoned-call cap, suspend reclassification, no catch-up), driven by <see cref="PulseCore"/>.
/// </summary>
internal sealed class PulseStream : IStatisticsObserver
{
    private readonly Lock _gate = new();
    private readonly PulseCore _core;
    private readonly IMonotonicClock _clock;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<long, RouteVerdict> _sentRoute = new();
    private readonly List<Task> _drains = [];

    private PulseConsumerView[] _views = [];
    private ContextRun _run;
    private ProbeSchedule? _schedule;
    private TimeSpan? _scheduleInterval;
    private TimeSpan? _lastSentAt;
    private bool _stopped;
    private RouteCheck _route = RouteCheck.NotChecked;
    private long _cadenceTicks; // stream cadence when the last schedule was built (read in the statistics lock)
    private ProbeOutcome? _lastOutcome;
    private TimeSpan? _lastRoundTrip;
    private long _dispatches;
    private long _lastDispatchTicks = -1;
    private DateTimeOffset? _lastSampleAtUtc;

    private long _missedSlots;
    private long _abandonedAttempts;
    private int _abandonedStillRunning;
    private long _transportExceptions;
    private long _suspendedAttempts;
    private long _routeRefusals;
    private long _backpressureSkips;
    private long _sharedSends;
    private int _inFlight;

    public PulseStream(PulseCore core, PulseStreamKey key, PulseProbeDefinition definition, TimeSpan creationInterval, IMonotonicClock clock, TimeProvider time, TimeSpan retainedHistory)
    {
        _core = core;
        Key = key;
        Definition = definition;
        _clock = clock;
        _time = time;
        Id = "pulse-" + Guid.NewGuid().ToString("N")[..12];

        // Sized for the creation cadence, never coarser than 1 s (a faster consumer joining later is still covered).
        var sizing = creationInterval < TimeSpan.FromSeconds(1) ? creationInterval : TimeSpan.FromSeconds(1);
        Options = StatisticsOptions.For(sizing, definition.Timeout, TimeSpan.FromSeconds(60), retainedHistory);
        _run = NewRun();
    }

    public string Id { get; }

    public PulseStreamKey Key { get; }

    public PulseProbeDefinition Definition { get; }

    public StatisticsOptions Options { get; }

    public bool IsSuspended { get; set; }

    public bool IsStopped
    {
        get
        {
            lock (_gate)
            {
                return _stopped;
            }
        }
    }

    public IReadOnlyList<PulseConsumerView> Views => Volatile.Read(ref _views);

    public MonitoringContext Context => Volatile.Read(ref _run).Context;

    internal StatisticsEngine Statistics => Volatile.Read(ref _run).Statistics;

    public int InFlight => Volatile.Read(ref _inFlight);

    public long MissedSlots => Interlocked.Read(ref _missedSlots);

    public long AbandonedAttempts => Interlocked.Read(ref _abandonedAttempts);

    public int AbandonedStillRunning => Volatile.Read(ref _abandonedStillRunning);

    public long TransportExceptions => Interlocked.Read(ref _transportExceptions);

    public long SuspendedAttempts => Interlocked.Read(ref _suspendedAttempts);

    public long RouteRefusals => Interlocked.Read(ref _routeRefusals);

    public long BackpressureSkips => Interlocked.Read(ref _backpressureSkips);

    public long SharedSends => Interlocked.Read(ref _sharedSends);

    public bool SendingSuspended => AbandonedStillRunning >= Options.MaxOutstandingRequests;

    public RouteCheck Route
    {
        get
        {
            lock (_gate)
            {
                return _route;
            }
        }
    }

    public (ProbeOutcome? Outcome, DateTimeOffset? AtUtc, TimeSpan? RoundTrip) Last
    {
        get
        {
            lock (_gate)
            {
                return (_lastOutcome, _lastSampleAtUtc, _lastRoundTrip);
            }
        }
    }

    /// <summary>
    /// Phase 6.4.1: transport operations actually invoked (after route, pause, cap and in-flight checks). A dispatch is
    /// an attempted probe operation, not a packet capture: the OS may still reject it (counted as a local error).
    /// </summary>
    public long Dispatches => Interlocked.Read(ref _dispatches);

    /// <summary>Monotonic time of the last dispatch (null: none yet).</summary>
    public TimeSpan? LastDispatchAt
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastDispatchTicks);
            return ticks >= 0 ? TimeSpan.FromTicks(ticks) : null;
        }
    }

    // ----- Consumers (called by the core under its lock) ------------------------------------------------------

    public void Attach(PulseConsumerView view)
    {
        lock (_gate)
        {
            view.Bind(this, _run.Statistics, NextSequenceUnderLock());
            Volatile.Write(ref _views, [.. _views, view]);
        }
    }

    public void Detach(PulseConsumerView view)
    {
        lock (_gate)
        {
            Volatile.Write(ref _views, _views.Where(v => !ReferenceEquals(v, view)).ToArray());
        }

        view.Release();
    }

    /// <summary>Active (non-paused) views.</summary>
    public IReadOnlyList<PulseConsumerView> ActiveViews => Views.Where(v => !v.IsPaused).ToList();

    /// <summary>Fastest requested cadence among active consumers, or null.</summary>
    public TimeSpan? EffectiveInterval
    {
        get
        {
            var active = ActiveViews;
            return active.Count == 0 ? null : active.Min(v => v.Subscription.Interval);
        }
    }

    /// <summary>Engine state of this stream (global pause first, then explicit suspension, then consumers, route, faults).</summary>
    public PulseStreamState StateFor(bool globallyPaused)
    {
        if (globallyPaused)
        {
            return PulseStreamState.Paused;
        }

        if (IsSuspended)
        {
            return PulseStreamState.Suspended;
        }

        var active = ActiveViews;
        if (active.Count == 0)
        {
            return PulseStreamState.Waiting;
        }

        if (SendingSuspended)
        {
            return PulseStreamState.Faulted;
        }

        return Route.Refuses && active.All(v => v.Subscription.Route == PulseRouteRequirement.InterfaceConstrained)
            ? PulseStreamState.RouteRefused
            : PulseStreamState.Active;
    }

    // ----- Scheduling (called by the core's RunDue, never concurrently for one stream) ------------------------

    /// <summary>
    /// Sends when the next slot is due. Returns the next due time (null when not sending). A stream that stops being
    /// eligible drops its schedule; the next schedule is anchored no earlier than one interval after the last send, so
    /// joining, resuming or re-cadencing never produces a burst.
    /// </summary>
    public TimeSpan? RunDue(bool eligible, TimeSpan now, out bool sent)
    {
        sent = false;
        var interval = eligible ? EffectiveInterval : null;
        PulseStreamEvent? gap = null;
        lock (_gate)
        {
            if (_stopped || interval is not { } every)
            {
                _schedule = null;
                _scheduleInterval = null;
                return null;
            }

            if (_schedule is null || _scheduleInterval != every)
            {
                var anchor = _lastSentAt is { } last && last + every > now ? last + every : now;
                _schedule = new ProbeSchedule(anchor, every);
                _scheduleInterval = every;
                Volatile.Write(ref _cadenceTicks, every.Ticks);
            }

            if (now < _schedule.NextDue)
            {
                return _schedule.NextDue;
            }

            var missedBefore = _schedule.MissedSlots;
            _schedule.Advance(now);
            Interlocked.Add(ref _missedSlots, _schedule.MissedSlots - missedBefore);
            if (_schedule.LastLateness >= AttemptTiming.ReportableGap(every))
            {
                gap = new PulseStreamEvent(PulseStreamEventKind.ScheduleGap, _clock.UtcNow, _schedule.LastLateness, _schedule.MissedSlots - missedBefore);
            }
        }

        if (gap is not null)
        {
            Raise(gap);
        }

        sent = TrySend(now);
        lock (_gate)
        {
            return _schedule?.NextDue;
        }
    }

    private bool TrySend(TimeSpan now)
    {
        // Route check (read-only system query) before anything is registered.
        var route = _core.CheckRoute(Definition);
        ContextRun run;
        long sequence;
        DateTimeOffset sentAtUtc;
        TaskCompletionSource completion;
        bool routeChanged;
        lock (_gate)
        {
            routeChanged = _route.Verdict != route.Verdict && !(_route.Verdict == RouteVerdict.NotChecked && route.Verdict == RouteVerdict.NotChecked);
            _route = route;
        }

        if (routeChanged)
        {
            Raise(new PulseStreamEvent(PulseStreamEventKind.RouteChanged, _clock.UtcNow, Route: route)); // transition only
        }

        lock (_gate)
        {
            if (_stopped)
            {
                return false;
            }

            run = _run;
            var active = _views.Where(v => !v.IsPaused).ToList();
            if (route.Refuses && active.Count > 0 && active.All(v => v.Subscription.Route == PulseRouteRequirement.InterfaceConstrained))
            {
                Interlocked.Increment(ref _routeRefusals); // nothing sent: never a loss
                return false;
            }

            if (AbandonedStillRunning >= Options.MaxOutstandingRequests)
            {
                run.Statistics.RecordSkippedSlot(); // the transport is not returning earlier calls: skip, never queue
                return false;
            }

            if (!_core.TryAcquireSlot(Key.AdapterId))
            {
                Interlocked.Increment(ref _backpressureSkips);
                run.Statistics.RecordSkippedSlot();
                return false;
            }

            sequence = run.NextSequence;
            sentAtUtc = _clock.UtcNow;
            _sentRoute[sequence] = route.Verdict; // read by the views when the send is registered
            if (!run.Statistics.TryRegisterSent(sequence, now))
            {
                _sentRoute.TryRemove(sequence, out _);
                _core.ReleaseSlot(Key.AdapterId);
                return false; // in-flight limit: counted as skipped, nothing queued
            }

            run.NextSequence++;
            _lastSentAt = now;
            Interlocked.Increment(ref _inFlight);
            Interlocked.Add(ref _sharedSends, Math.Max(0, active.Count - 1));
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            run.InFlight[sequence] = completion.Task;
        }

        _ = ExecuteAttemptAsync(run, sequence, now, sentAtUtc, route, completion);
        return true;
    }

    private async Task ExecuteAttemptAsync(ContextRun run, long sequence, TimeSpan sentAt, DateTimeOffset sentAtUtc, RouteCheck route, TaskCompletionSource completion)
    {
        var timeout = Definition.Timeout;
        var outcome = ProbeOutcome.LocalError;
        TimeSpan? rtt = null;
        int? rcode = null;
        var usedTcp = false;
        var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
        Task<ProbeResponse>? probeTask = null;
        var abandoned = false;
        try
        {
            // Pinned by key only: the wire behaviour of a stream never changes with who has joined it.
            var index = Key.InterfacePinned ? route.IntendedInterfaceIndex : null;
            var request = new ProbeRequest(run.Context, sequence, timeout, index);
            Interlocked.Exchange(ref _lastDispatchTicks, sentAt.Ticks);
            var dispatch = Interlocked.Increment(ref _dispatches);
            _core.OnDispatched(this, dispatch); // the transport is invoked right after: real work only, never decorative
            probeTask = Key.Transport.ExecuteAsync(request, attemptCts.Token).AsTask();
            var response = await probeTask.WaitAsync(AttemptTiming.HardDeadline(timeout), _time, run.Token).ConfigureAwait(false);
            outcome = AttemptTiming.OutcomeOf(response, timeout);
            if (outcome == response.Outcome)
            {
                rtt = response.RoundTripTime;
                rcode = response.DnsResponseCode;
                usedTcp = response.DnsUsedTcp;
            }
        }
        catch (TimeoutException)
        {
            outcome = ProbeOutcome.Timeout; // the transport exceeded the hard deadline
            abandoned = true;
            Interlocked.Increment(ref _abandonedAttempts);
        }
        catch (OperationCanceledException) when (run.Token.IsCancellationRequested)
        {
            outcome = ProbeOutcome.Cancelled; // stop, renewal, pause: never loss
        }
        catch (OperationCanceledException)
        {
            outcome = ProbeOutcome.Timeout; // the transport cancelled itself: its own timeout
        }
        catch (Exception)
        {
            outcome = ProbeOutcome.LocalError; // engine / transport error, not a network loss
            Interlocked.Increment(ref _transportExceptions);
        }
        finally
        {
            try
            {
                var completedAt = _clock.Elapsed;
                if (completedAt < sentAt)
                {
                    completedAt = sentAt;
                }

                if (AttemptTiming.WasInterruptedBySuspend(outcome, completedAt - sentAt, timeout))
                {
                    outcome = ProbeOutcome.Cancelled; // the computer slept during the attempt
                    Interlocked.Increment(ref _suspendedAttempts);
                }

                run.Statistics.RecordResult(new ProbeResult(
                    run.Context.Id, sequence, sentAt, completedAt, sentAtUtc, outcome, rtt, Key.Transport.Origin, rcode, usedTcp));
                if (outcome != ProbeOutcome.Cancelled)
                {
                    lock (_gate)
                    {
                        _lastOutcome = outcome;
                        _lastSampleAtUtc = _clock.UtcNow;
                        _lastRoundTrip = outcome.IsSuccess() ? rtt : null;
                    }
                }
            }
            finally
            {
                run.InFlight.TryRemove(sequence, out _);
                Interlocked.Decrement(ref _inFlight);
                _core.ReleaseSlot(Key.AdapterId);
                ReleaseAttempt(attemptCts, probeTask, abandoned);
                completion.TrySetResult();
            }
        }
    }

    private void ReleaseAttempt(CancellationTokenSource attemptCts, Task<ProbeResponse>? probeTask, bool abandoned)
    {
        if (probeTask is null || probeTask.IsCompleted)
        {
            _ = probeTask?.Exception;
            attemptCts.Dispose();
            return;
        }

        try
        {
            attemptCts.Cancel();
        }
        catch (AggregateException)
        {
            // A transport's cancellation callback threw; the call is abandoned anyway.
        }

        if (abandoned)
        {
            Interlocked.Increment(ref _abandonedStillRunning);
        }

        probeTask.ContinueWith(
            (task, state) =>
            {
                _ = task.Exception;
                ((CancellationTokenSource)state!).Dispose();
                if (abandoned)
                {
                    Interlocked.Decrement(ref _abandonedStillRunning);
                }
            },
            attemptCts,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    // ----- Pause, renewal, stop -------------------------------------------------------------------------------

    /// <summary>Cancels what is in flight (recorded as cancelled, never loss) and forgets the schedule.</summary>
    public void CancelInFlight()
    {
        lock (_gate)
        {
            _schedule = null;
            _scheduleInterval = null;
            if (_stopped)
            {
                return;
            }

            var current = _run;
            current.Cancel();
            _drains.RemoveAll(static t => t.IsCompleted);
            _drains.Add(DrainInFlightAsync(current));
            _run = current.Continue(_core.ShutdownToken); // same context and statistics, fresh cancellation token
        }
    }

    /// <summary>Starts a new measurement context (resume from sleep, explicit renewal): views restart their statistics.</summary>
    public void RenewContext()
    {
        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            var ended = _run;
            ended.Cancel();
            _drains.RemoveAll(static t => t.IsCompleted);
            _drains.Add(DrainAsync(ended));
            _run = NewRun();
            _schedule = null;
            _scheduleInterval = null;
            foreach (var view in _views)
            {
                view.Rebase(_run.Statistics, _run.NextSequence);
            }
        }

        Raise(new PulseStreamEvent(PulseStreamEventKind.ContextRenewed, _clock.UtcNow));
    }

    /// <summary>Stops sending and waits until every request is recorded and every resource released.</summary>
    public Task StopAsync()
    {
        Task[] drains;
        lock (_gate)
        {
            if (!_stopped)
            {
                _stopped = true;
                _run.Cancel();
                _drains.Add(DrainAsync(_run));
            }

            drains = [.. _drains];
            _drains.Clear();
        }

        return Task.WhenAll(drains);
    }

    private static async Task DrainAsync(ContextRun run)
    {
        await Task.WhenAll(run.InFlight.Values.ToArray()).ConfigureAwait(false);
        run.Statistics.CancelAllPending();
        run.DisposeTokenSource();
    }

    private static async Task DrainInFlightAsync(ContextRun run)
    {
        await Task.WhenAll(run.InFlight.Values.ToArray()).ConfigureAwait(false);
        run.DisposeTokenSource();
    }

    private long NextSequenceUnderLock() => _run.NextSequence;

    private ContextRun NewRun()
    {
        var context = MonitoringContext.Create(
            Definition.ContextKind,
            Definition.AdapterId,
            Definition.AdapterName ?? Definition.AdapterId,
            Definition.SourceAddress,
            Definition.Target.Trim(),
            Definition.InterfaceBindingGuaranteed,
            Definition.Protocol == ProbeProtocol.Dns ? Definition.DnsQueryName : null);
        var statistics = new StatisticsEngine(context, Options, _clock) { Observer = this };
        return new ContextRun(context, statistics, CancellationTokenSource.CreateLinkedTokenSource(_core.ShutdownToken));
    }

    private void Raise(PulseStreamEvent e)
    {
        foreach (var view in Views)
        {
            view.RaiseStreamEvent(e);
        }
    }

    // ----- IStatisticsObserver (inside the statistics lock) -----------------------------------------------------

    void IStatisticsObserver.OnSent(long sequenceNumber, TimeSpan sentAt)
    {
        // A send with no recorded verdict is treated as unavailable (never accepted by a constrained consumer).
        var verdict = _sentRoute.TryGetValue(sequenceNumber, out var v) ? v : RouteVerdict.Unavailable;
        var cadence = TimeSpan.FromTicks(Volatile.Read(ref _cadenceTicks));
        foreach (var view in Volatile.Read(ref _views))
        {
            view.OnSent(sequenceNumber, sentAt, verdict, cadence);
        }
    }

    void IStatisticsObserver.OnFinalized(FinalizedSample sample, ProbeResult result)
    {
        _sentRoute.TryRemove(sample.SequenceNumber, out _);
        foreach (var view in Volatile.Read(ref _views))
        {
            view.OnFinalized(sample, result);
        }
    }

    void IStatisticsObserver.OnCancelled(long sequenceNumber)
    {
        _sentRoute.TryRemove(sequenceNumber, out _);
        foreach (var view in Volatile.Read(ref _views))
        {
            view.OnCancelled(sequenceNumber);
        }
    }

    /// <summary>One measurement context: statistics, sequence numbers and the requests sent in it.</summary>
    private sealed class ContextRun
    {
        private readonly CancellationTokenSource _cts;

        public ContextRun(MonitoringContext context, StatisticsEngine statistics, CancellationTokenSource cts, ConcurrentDictionary<long, Task>? inFlight = null, long nextSequence = 1)
        {
            Context = context;
            Statistics = statistics;
            _cts = cts;
            Token = cts.Token;
            InFlight = inFlight ?? new ConcurrentDictionary<long, Task>();
            NextSequence = nextSequence;
        }

        public MonitoringContext Context { get; }

        public StatisticsEngine Statistics { get; }

        public CancellationToken Token { get; }

        public long NextSequence { get; set; }

        public ConcurrentDictionary<long, Task> InFlight { get; }

        /// <summary>The same context with a fresh cancellation token (after a pause cancelled what was in flight).</summary>
        public ContextRun Continue(CancellationToken shutdown = default) =>
            new(Context, Statistics, CancellationTokenSource.CreateLinkedTokenSource(shutdown), new ConcurrentDictionary<long, Task>(), NextSequence);

        public void Cancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already drained.
            }
        }

        public void DisposeTokenSource() => _cts.Dispose();
    }
}
