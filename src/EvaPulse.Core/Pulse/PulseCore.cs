using System.Collections.Concurrent;
using System.Net;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Models;

namespace EvaPulse.Core.Pulse;

/// <summary>
/// Phase 6.4 — Pulse Core: the one application-scoped engine through which every recurring ICMP / DNS measurement goes
/// (Classic monitoring, IP instances, later Pulse / Explorer / Monitor). Independent of WPF and of widget visibility.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Leases.</b> A consumer subscribes with a stable id, a purpose, a probe definition, a cadence and a window
/// (<see cref="Subscribe"/>). Subscribing again with the same id updates the lease (idempotent).</item>
/// <item><b>Sharing.</b> Consumers whose definitions are equivalent on the wire (transport, protocol, interface,
/// source, target, timeout, DNS name) share one stream: one send per slot whatever the number of consumers. Anything
/// else (another interface, source, timeout, resolver, name…) is a separate stream: measurements are never mixed.</item>
/// <item><b>Cadence.</b> The stream runs at the fastest active requested interval; slower consumers follow their
/// <see cref="PulseCadencePolicy"/> (never fabricated samples). Joining, leaving, pausing and resuming recompute it;
/// the schedule is re-anchored after the last send, so there is never a burst.</item>
/// <item><b>Sending rules</b> (from Phases 1–5): drift-free schedule, no catch-up after a gap, hard deadline, bounded
/// abandoned calls, failures during sleep reclassified as cancelled; bounded in-flight requests per stream, per
/// interface and overall (excess slots are skipped, never queued).</item>
/// <item><b>Pause.</b> Consumer pause, stream suspension (remembered for its key until explicitly resumed, runtime
/// only) and global pause are independent; pausing cancels in-flight work (cancelled, never loss) and keeps
/// subscriptions, histories and settings. Global resume never undoes a stream suspension or a consumer pause.</item>
/// <item><b>Release.</b> The last consumer leaving stops its stream and releases its resources.
/// <see cref="DisposeAsync"/> stops everything (application quit): no background work after exit.</item>
/// </list>
/// Read-only: never changes any network configuration.
/// </remarks>
public sealed class PulseCore : IAsyncDisposable
{
    /// <summary>Fastest cadence a consumer may ask for.</summary>
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>Slowest cadence a consumer may ask for.</summary>
    public static readonly TimeSpan MaximumInterval = TimeSpan.FromHours(1);

    private readonly Lock _gate = new();
    private readonly IMonotonicClock _clock;
    private readonly TimeProvider _time;
    private readonly PulseCoreOptions _options;
    private readonly IRouteVerifier? _routes;
    private readonly IReadOnlyDictionary<ProbeProtocol, IProbe> _transports;
    private readonly Dictionary<PulseStreamKey, PulseStream> _streams = [];
    private readonly Dictionary<string, PulseLease> _leases = new(StringComparer.Ordinal);
    private readonly HashSet<PulseStreamKey> _suspendedKeys = [];
    private readonly ConcurrentDictionary<string, int> _perInterface = new(StringComparer.Ordinal);
    private readonly List<Task> _drains = [];
    private readonly CancellationTokenSource _shutdown = new();

    private bool _paused;
    private bool _disposed;
    private bool _loopFaulted;
    private int _inFlight;
    private long _totalSent;
    private long _savedBySharing;
    private TimeSpan? _nextDue;
    private Task? _loop;
    private CancellationTokenSource? _waitCts;
    private bool _wakeRequested;

    /// <param name="clock">Monotonic clock (scheduling and timestamps).</param>
    /// <param name="time">Timers (scheduler waits, hard deadlines).</param>
    /// <param name="options">Limits and scheduling mode.</param>
    /// <param name="routes">Route verification (null: routes are reported as not checked).</param>
    /// <param name="transports">Default transport per protocol (a definition may name its own).</param>
    public PulseCore(IMonotonicClock clock, TimeProvider time, PulseCoreOptions? options = null, IRouteVerifier? routes = null,
        IReadOnlyDictionary<ProbeProtocol, IProbe>? transports = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(time);
        _clock = clock;
        _time = time;
        _options = options ?? new PulseCoreOptions();
        _routes = routes;
        _transports = transports ?? new Dictionary<ProbeProtocol, IProbe>();
        if (!_options.ManualScheduling)
        {
            _loop = Task.Run(LoopAsync);
        }
    }

    /// <summary>Structure or state changed (lease, pause, suspension). Not raised per sample. Handler exceptions are swallowed.</summary>
    public event EventHandler? Changed;

    /// <summary>
    /// Phase 6.4.1: raised once per real transport dispatch of a stream (one per shared send, whatever the number of
    /// consumers), on the engine's thread, immediately before the transport is invoked. Never raised for refused,
    /// skipped, paused or cancelled-before-dispatch slots. A dispatch is not a response, nor a captured packet.
    /// Handlers must be cheap (marshal / coalesce); exceptions are swallowed.
    /// </summary>
    public event EventHandler<PulseDispatchEventArgs>? Dispatched;

    /// <summary>Total real dispatches since the core started (monotonic).</summary>
    public long TotalDispatches => Interlocked.Read(ref _totalDispatches);

    private long _totalDispatches;

    internal void OnDispatched(PulseStream stream, long streamDispatch)
    {
        var total = Interlocked.Increment(ref _totalDispatches);
        var handler = Dispatched;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(this, new PulseDispatchEventArgs(stream.Id, streamDispatch, total, Clock.Elapsed));
        }
        catch (Exception)
        {
            // A display handler never breaks the engine.
        }
    }

    internal CancellationToken ShutdownToken => _shutdown.Token;

    /// <summary>Time base of every sample timestamp of this core.</summary>
    public IMonotonicClock Clock => _clock;

    /// <summary>6.5-m3: wall clock of the core (display of local times only; ordering uses <see cref="Clock"/>).</summary>
    public TimeProvider Time => _time;

    /// <summary>Global monitoring pause (runtime only).</summary>
    public bool IsPaused
    {
        get
        {
            lock (_gate)
            {
                return _paused;
            }
        }
    }

    /// <summary>Next due slot over every sending stream (manual scheduling), or null.</summary>
    public TimeSpan? NextDue
    {
        get
        {
            lock (_gate)
            {
                return _nextDue;
            }
        }
    }

    // ----- Leases ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Subscribes (or updates the lease of <see cref="PulseSubscription.ConsumerId"/>). Throws
    /// <see cref="ArgumentException"/> for an invalid request, <see cref="InvalidOperationException"/> without a transport,
    /// <see cref="ObjectDisposedException"/> after quit.
    /// </summary>
    public PulseLease Subscribe(PulseSubscription subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        var errors = subscription.Validate();
        if (errors.Count > 0)
        {
            throw new ArgumentException("Invalid Pulse subscription: " + string.Join(" ", errors), nameof(subscription));
        }

        PulseLease lease;
        Task? drain = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_leases.TryGetValue(subscription.ConsumerId, out var existing))
            {
                drain = UpdateUnderLock(existing, subscription);
                lease = existing;
            }
            else
            {
                lease = new PulseLease(this, AttachUnderLock(subscription, paused: false));
                _leases[subscription.ConsumerId] = lease;
            }
        }

        TrackDrain(drain);
        Wake();
        RaiseChanged();
        return lease;
    }

    internal void Update(PulseLease lease, PulseSubscription subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        var errors = subscription.Validate();
        if (errors.Count > 0)
        {
            throw new ArgumentException("Invalid Pulse subscription: " + string.Join(" ", errors), nameof(subscription));
        }

        if (subscription.ConsumerId != lease.ConsumerId)
        {
            throw new ArgumentException("A lease keeps its consumer id.", nameof(subscription));
        }

        Task? drain;
        lock (_gate)
        {
            if (_disposed || !_leases.TryGetValue(lease.ConsumerId, out var current) || !ReferenceEquals(current, lease))
            {
                return; // released or quitting
            }

            drain = UpdateUnderLock(lease, subscription);
        }

        TrackDrain(drain);
        Wake();
        RaiseChanged();
    }

    private Task? UpdateUnderLock(PulseLease lease, PulseSubscription subscription)
    {
        var view = lease.View;
        var oldKey = KeyOf(view.Subscription);
        var newKey = KeyOf(subscription);
        if (oldKey.Equals(newKey))
        {
            view.Subscription = subscription; // cadence, window, policy, route requirement: same stream
            return null;
        }

        // Another measurement: a new stream view (statistics never mix); the old stream stops if it was the last consumer.
        var drain = DetachUnderLock(view);
        lease.View = AttachUnderLock(subscription, view.IsPaused);
        return drain;
    }

    private PulseConsumerView AttachUnderLock(PulseSubscription subscription, bool paused)
    {
        var key = KeyOf(subscription);
        if (!_streams.TryGetValue(key, out var stream))
        {
            stream = new PulseStream(this, key, subscription.Probe, subscription.Interval, _clock, _time, _options.RetainedHistory)
            {
                IsSuspended = _suspendedKeys.Contains(key),
            };
            _streams[key] = stream;
        }

        var view = new PulseConsumerView(subscription, _clock) { IsPaused = paused };
        stream.Attach(view);
        return view;
    }

    private Task? DetachUnderLock(PulseConsumerView view)
    {
        var key = KeyOf(view.Subscription);
        if (!_streams.TryGetValue(key, out var stream))
        {
            view.Release();
            return null;
        }

        stream.Detach(view);
        if (stream.Views.Count > 0)
        {
            if (stream.ActiveViews.Count == 0)
            {
                stream.CancelInFlight(); // nobody active is left: nothing in flight for no one
            }

            return null;
        }

        _streams.Remove(key); // the last consumer left: the stream stops and releases everything
        return stream.StopAsync();
    }

    /// <summary>Releases a lease (its stream stops when it was the last consumer). Completes when that stream has drained.</summary>
    internal Task Release(PulseLease lease)
    {
        Task? drain;
        lock (_gate)
        {
            if (!_leases.TryGetValue(lease.ConsumerId, out var current) || !ReferenceEquals(current, lease))
            {
                return Task.CompletedTask;
            }

            _leases.Remove(lease.ConsumerId);
            drain = DetachUnderLock(lease.View);
        }

        Wake();
        RaiseChanged();
        return drain ?? Task.CompletedTask;
    }

    /// <summary>
    /// Phase 6.4.1 (Probe Manager): pauses one consumer by id — it stays subscribed (not released), its owner keeps
    /// its lease. False when no such consumer.
    /// </summary>
    public bool PauseConsumer(string consumerId) => SetConsumerPaused(consumerId, true);

    /// <summary>Phase 6.4.1: resumes one consumer's own pause (never a stream suspension or the global pause).</summary>
    public bool ResumeConsumer(string consumerId) => SetConsumerPaused(consumerId, false);

    private bool SetConsumerPaused(string consumerId, bool paused)
    {
        PulseLease? lease;
        lock (_gate)
        {
            _leases.TryGetValue(consumerId ?? string.Empty, out lease);
        }

        if (lease is null)
        {
            return false;
        }

        SetConsumerPaused(lease, paused);
        return true;
    }

    internal void SetConsumerPaused(PulseLease lease, bool paused)
    {
        lock (_gate)
        {
            if (!_leases.TryGetValue(lease.ConsumerId, out var current) || !ReferenceEquals(current, lease) || lease.View.IsPaused == paused)
            {
                return;
            }

            lease.View.IsPaused = paused;
            if (paused && _streams.TryGetValue(KeyOf(lease.View.Subscription), out var stream) && stream.ActiveViews.Count == 0)
            {
                stream.CancelInFlight();
            }
        }

        Wake();
        RaiseChanged();
    }

    internal void RenewContext(PulseLease lease)
    {
        PulseStream? stream;
        lock (_gate)
        {
            _streams.TryGetValue(KeyOf(lease.View.Subscription), out stream);
        }

        stream?.RenewContext();
        Wake();
    }

    // ----- Pause / suspend --------------------------------------------------------------------------------------

    /// <summary>
    /// Global pause of recurring monitoring: in-flight requests cancelled (never loss), nothing scheduled while paused;
    /// subscriptions, histories, settings, stream suspensions and consumer pauses are kept. New subscribers wait too.
    /// </summary>
    public void PauseAll()
    {
        lock (_gate)
        {
            if (_paused || _disposed)
            {
                return;
            }

            _paused = true;
            foreach (var stream in _streams.Values)
            {
                stream.CancelInFlight();
            }
        }

        Wake();
        RaiseChanged();
    }

    /// <summary>Ends the global pause: only streams that are not suspended and have an active consumer send again.</summary>
    public void ResumeAll()
    {
        lock (_gate)
        {
            if (!_paused)
            {
                return;
            }

            _paused = false;
        }

        Wake();
        RaiseChanged();
    }

    /// <summary>Suspends one stream until <see cref="ResumeStream"/> (remembered for its measurement while the application runs).</summary>
    /// <returns>False when no such stream exists.</returns>
    public bool SuspendStream(string streamId)
    {
        lock (_gate)
        {
            if (_streams.Values.FirstOrDefault(s => s.Id == streamId) is not { } stream)
            {
                return false;
            }

            if (!stream.IsSuspended)
            {
                stream.IsSuspended = true;
                _suspendedKeys.Add(stream.Key);
                stream.CancelInFlight();
            }
        }

        Wake();
        RaiseChanged();
        return true;
    }

    /// <summary>Resumes a suspended stream (consumer pauses and the global pause still apply).</summary>
    public bool ResumeStream(string streamId)
    {
        lock (_gate)
        {
            if (_streams.Values.FirstOrDefault(s => s.Id == streamId) is not { } stream)
            {
                return false;
            }

            stream.IsSuspended = false;
            _suspendedKeys.Remove(stream.Key);
        }

        Wake();
        RaiseChanged();
        return true;
    }

    // ----- 6.5-m2: operating-system sleep ---------------------------------------------------------------------

    private bool _systemSuspended;

    /// <summary>6.5-m3: raised after a real suspend (true) or resume (false) signal, on the signalling thread.</summary>
    public event EventHandler<bool>? SystemPowerChanged;

    /// <summary>True between a real suspend signal and the following resume.</summary>
    public bool IsSystemSuspended
    {
        get
        {
            lock (_gate)
            {
                return _systemSuspended;
            }
        }
    }

    /// <summary>
    /// The computer is about to sleep: every in-flight request is cancelled (recorded as cancelled, never loss) and
    /// nothing is sent until <see cref="NotifySystemResumed"/>. Leases, pauses and histories are kept.
    /// </summary>
    public void NotifySystemSuspending()
    {
        lock (_gate)
        {
            if (_systemSuspended || _disposed)
            {
                return;
            }

            _systemSuspended = true;
            foreach (var stream in _streams.Values)
            {
                stream.CancelInFlight();
            }
        }

        Wake();
        RaiseChanged();
        SystemPowerChanged?.Invoke(this, true);
    }

    /// <summary>
    /// The computer resumed: every stream starts a new context (a gap, not a loss: what was measured before the sleep is
    /// history) and its schedule restarts from now — no catch-up burst for the slots missed while asleep. Pauses (global,
    /// stream, consumer) still apply. Also safe without a preceding suspend signal.
    /// </summary>
    public void NotifySystemResumed()
    {
        PulseStream[] streams;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _systemSuspended = false;
            streams = [.. _streams.Values];
        }

        foreach (var stream in streams)
        {
            stream.RenewContext();
        }

        Wake();
        RaiseChanged();
        SystemPowerChanged?.Invoke(this, false);
    }

    // ----- Scheduling -------------------------------------------------------------------------------------------

    /// <summary>
    /// Sends every due slot now (the background loop calls it; with <see cref="PulseCoreOptions.ManualScheduling"/> the
    /// owner does). Returns the number of requests started.
    /// </summary>
    public int RunDue()
    {
        PulseStream[] streams;
        bool paused;
        lock (_gate)
        {
            if (_disposed)
            {
                return 0;
            }

            streams = [.. _streams.Values];
            paused = _paused || _systemSuspended; // m2: nothing is sent while the computer sleeps
        }

        var now = _clock.Elapsed;
        TimeSpan? next = null;
        var started = 0;
        foreach (var stream in streams)
        {
            var due = stream.RunDue(!paused && !stream.IsSuspended, now, out var sent);
            if (sent)
            {
                started++;
                Interlocked.Increment(ref _totalSent);
                Interlocked.Add(ref _savedBySharing, Math.Max(0, stream.ActiveViews.Count - 1));
            }

            if (due is { } d && (next is null || d < next))
            {
                next = d;
            }
        }

        lock (_gate)
        {
            _nextDue = next;
        }

        return started;
    }

    private async Task LoopAsync()
    {
        var token = _shutdown.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                RunDue();
                TimeSpan? next;
                CancellationTokenSource wait;
                lock (_gate)
                {
                    next = _nextDue;
                    if (_wakeRequested)
                    {
                        _wakeRequested = false;
                        continue;
                    }

                    wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                    _waitCts = wait;
                }

                try
                {
                    var delay = next is { } due ? due - _clock.Elapsed : Timeout.InfiniteTimeSpan;
                    if (next is not null && delay < TimeSpan.FromMilliseconds(1))
                    {
                        delay = TimeSpan.FromMilliseconds(1);
                    }

                    await Task.Delay(delay, _time, wait.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Woken (new lease, cadence, pause…) or shutting down.
                }
                finally
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_waitCts, wait))
                        {
                            _waitCts = null;
                        }
                    }

                    wait.Dispose();
                }
            }
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            lock (_gate)
            {
                _loopFaulted = true; // reported by the snapshot (scheduler health), never hidden
            }
        }
    }

    private void Wake()
    {
        lock (_gate)
        {
            _wakeRequested = true;
            try
            {
                _waitCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The wait just ended.
            }
        }
    }

    internal bool TryAcquireSlot(string adapterId)
    {
        if (Interlocked.Increment(ref _inFlight) > _options.MaxInFlight)
        {
            Interlocked.Decrement(ref _inFlight);
            return false;
        }

        var perInterface = _perInterface.AddOrUpdate(adapterId, 1, static (_, n) => n + 1);
        if (perInterface > _options.MaxInFlightPerInterface)
        {
            _perInterface.AddOrUpdate(adapterId, 0, static (_, n) => n - 1);
            Interlocked.Decrement(ref _inFlight);
            return false;
        }

        return true;
    }

    internal void ReleaseSlot(string adapterId)
    {
        Interlocked.Decrement(ref _inFlight);
        _perInterface.AddOrUpdate(adapterId, 0, static (_, n) => Math.Max(0, n - 1));
    }

    internal RouteCheck CheckRoute(PulseProbeDefinition definition)
    {
        if (_routes is null)
        {
            return RouteCheck.NotChecked;
        }

        if (!IPAddress.TryParse(definition.Target.Trim(), out var destination))
        {
            return new RouteCheck(RouteVerdict.Unavailable, null, null, "The target is not an IP address.");
        }

        try
        {
            return _routes.Check(definition.AdapterId, definition.SourceAddress, destination);
        }
        catch (Exception ex)
        {
            // A failed check is never "not checked": constrained consumers must not accept the send.
            return new RouteCheck(RouteVerdict.Unavailable, null, null, "Route check failed: " + ex.Message);
        }
    }

    private PulseStreamKey KeyOf(PulseSubscription subscription)
    {
        var transport = subscription.Probe.Transport
                        ?? (_transports.TryGetValue(subscription.Probe.Protocol, out var t) ? t : null)
                        ?? throw new InvalidOperationException($"No {subscription.Probe.Protocol} transport is available.");
        return PulseStreamKey.Of(subscription, transport);
    }

    // ----- Snapshot ---------------------------------------------------------------------------------------------

    /// <summary>Immutable snapshot for the future Pulse Core Manager. Never sends anything.</summary>
    public PulseCoreSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            var streams = _streams.Values.Select(SnapshotOf).OrderBy(s => s.AdapterName, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Target, StringComparer.Ordinal).ToList();
            var health = _disposed ? PulseSchedulerHealth.Stopped
                : _loopFaulted ? PulseSchedulerHealth.Faulted
                : streams.Count == 0 ? PulseSchedulerHealth.Idle
                : streams.Any(s => s.State == PulseStreamState.Faulted) ? PulseSchedulerHealth.Degraded
                : PulseSchedulerHealth.Healthy;
            return new PulseCoreSnapshot
            {
                IsPaused = _paused,
                Health = health,
                Streams = streams,
                ActiveStreams = streams.Count(s => s.State == PulseStreamState.Active),
                Consumers = _leases.Count,
                SharedStreams = streams.Count(s => s.Consumers.Count > 1),
                InFlight = Volatile.Read(ref _inFlight),
                SendsSavedBySharing = Interlocked.Read(ref _savedBySharing),
                TotalSent = Interlocked.Read(ref _totalSent),
                TotalDispatches = Interlocked.Read(ref _totalDispatches),
            };
        }
    }

    private PulseStreamSnapshot SnapshotOf(PulseStream stream)
    {
        var state = stream.StateFor(_paused || _systemSuspended);
        var statistics = stream.Statistics.GetSnapshot();
        var (outcome, at, rtt) = stream.Last;
        var route = stream.Route;
        return new PulseStreamSnapshot
        {
            StreamId = stream.Id,
            Protocol = stream.Definition.Protocol,
            AdapterId = stream.Definition.AdapterId,
            AdapterName = stream.Definition.AdapterName ?? stream.Definition.AdapterId,
            SourceAddress = stream.Definition.SourceAddress?.ToString(),
            Target = stream.Definition.Target,
            DnsQueryName = stream.Definition.DnsQueryName,
            TransportName = stream.Key.Transport.GetType().Name,
            EffectiveInterval = state == PulseStreamState.Active ? stream.EffectiveInterval : null,
            Timeout = stream.Definition.Timeout,
            State = state,
            IsSuspended = stream.IsSuspended,
            ContextId = stream.Context.Id,
            Consumers = stream.Views.Select(v =>
            {
                var brief = v.Brief();
                return new PulseConsumerSnapshot(
                    v.ConsumerId, v.Subscription.ConsumerName, v.Subscription.Purpose, v.Subscription.Interval, v.Subscription.CadencePolicy,
                    v.Subscription.Route, v.IsPaused, StateOf(v, stream, state))
                {
                    Samples = brief.Samples,
                    Excluded = brief.Excluded,
                    LastOutcome = brief.Latest?.Outcome,
                    LastRoundTrip = brief.Latest?.RoundTripTime,
                };
            }).ToList(),
            Route = route,
            LastOutcome = outcome,
            LastSampleAtUtc = at,
            LastRoundTrip = rtt,
            Dispatches = stream.Dispatches,
            LastDispatchAt = stream.LastDispatchAt,
            InterfacePinned = stream.Key.InterfacePinned,
            Sent = statistics.Sent,
            InFlight = stream.InFlight,
            Skipped = statistics.Skipped,
            MissedSlots = stream.MissedSlots,
            AbandonedAttempts = stream.AbandonedAttempts,
            TransportExceptions = stream.TransportExceptions,
            RouteRefusals = stream.RouteRefusals,
            BackpressureSkips = stream.BackpressureSkips,
        };
    }

    /// <summary>State of a consumer's view (released, own pause, waiting on suspension / global pause, route, active).</summary>
    public PulseConsumerState StateOf(PulseConsumerView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        if (view.IsReleased)
        {
            return PulseConsumerState.Released;
        }

        lock (_gate)
        {
            var stream = _streams.Values.FirstOrDefault(s => s.Views.Contains(view));
            return stream is null ? PulseConsumerState.Released : StateOf(view, stream, stream.StateFor(_paused || _systemSuspended));
        }
    }

    private static PulseConsumerState StateOf(PulseConsumerView view, PulseStream stream, PulseStreamState streamState)
    {
        if (view.IsPaused)
        {
            return PulseConsumerState.Paused;
        }

        if (streamState is PulseStreamState.Paused or PulseStreamState.Suspended)
        {
            return PulseConsumerState.Waiting;
        }

        if (view.Subscription.Route == PulseRouteRequirement.InterfaceConstrained)
        {
            switch (stream.Route.Verdict)
            {
                case RouteVerdict.Mismatch:
                    return PulseConsumerState.RouteMismatch;
                case RouteVerdict.Unavailable:
                    return PulseConsumerState.RouteUnavailable;
            }
        }

        return PulseConsumerState.Active;
    }

    // ----- Shutdown ---------------------------------------------------------------------------------------------

    /// <summary>Application quit: every stream stops and drains, the scheduler ends. Idempotent.</summary>
    public async ValueTask DisposeAsync()
    {
        Task[] drains;
        lock (_gate)
        {
            if (_disposed)
            {
                drains = [];
            }
            else
            {
                _disposed = true;
                foreach (var lease in _leases.Values)
                {
                    lease.View.Release();
                }

                _leases.Clear();
                var stops = _streams.Values.Select(s => s.StopAsync()).ToList();
                _streams.Clear();
                _drains.AddRange(stops);
                drains = [.. _drains];
                _drains.Clear();
            }
        }

        _shutdown.Cancel();
        Wake();
        if (_loop is not null)
        {
            await _loop.ConfigureAwait(false);
        }

        await Task.WhenAll(drains).ConfigureAwait(false);
    }

    private void TrackDrain(Task? drain)
    {
        if (drain is null)
        {
            return;
        }

        lock (_gate)
        {
            _drains.RemoveAll(static t => t.IsCompleted);
            _drains.Add(drain);
        }
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception)
        {
            // A faulty observer must never break the engine.
        }
    }
}

/// <summary>A consumer's lease on Pulse Core. Release it (dispose) when the consumer stops; idempotent.</summary>
public sealed class PulseLease : IAsyncDisposable
{
    private readonly PulseCore _core;
    private PulseConsumerView _view;

    internal PulseLease(PulseCore core, PulseConsumerView view)
    {
        _core = core;
        _view = view;
        ConsumerId = view.ConsumerId;
    }

    public string ConsumerId { get; }

    /// <summary>The current view (a new one when the measurement itself changed through <see cref="Update"/>).</summary>
    public PulseConsumerView View
    {
        get => Volatile.Read(ref _view);
        internal set => Volatile.Write(ref _view, value);
    }

    public PulseSubscription Subscription => View.Subscription;

    public bool IsPaused => View.IsPaused;

    public bool IsReleased => View.IsReleased;

    /// <summary>Updates cadence / window / policy (same stream) or the measurement (new stream, new view).</summary>
    public void Update(PulseSubscription subscription) => _core.Update(this, subscription);

    /// <summary>Pauses this consumer only (other consumers of the stream continue).</summary>
    public void Pause() => _core.SetConsumerPaused(this, true);

    public void Resume() => _core.SetConsumerPaused(this, false);

    /// <summary>Starts a new measurement context for the whole stream (after a sleep): statistics restart for every consumer.</summary>
    public void RenewContext() => _core.RenewContext(this);

    /// <summary>State of this consumer.</summary>
    public PulseConsumerState State => _core.StateOf(View);

    /// <summary>Releases the lease; completes when its stream (if this was its last consumer) has drained.</summary>
    public Task ReleaseAsync() => _core.Release(this);

    public ValueTask DisposeAsync() => new(ReleaseAsync());
}
