using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Configuration;
using EvaPulse.Core.Models;
using EvaPulse.Core.Pulse;

namespace EvaPulse.Core.Monitoring;

/// <summary>
/// Runs the three independent probes for one monitoring session at a time.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Independent probes.</b> Each probe has its own loop and never waits for a previous
/// request: a slow or silent target cannot delay its own schedule nor the other probes.</item>
/// <item><b>Monotonic, drift-free scheduling</b> via <see cref="ProbeSchedule"/>.</item>
/// <item><b>Bounded concurrency.</b> In-flight requests are capped per probe; extra slots are skipped, never queued.</item>
/// <item><b>Timeouts</b> are reported by the probe and enforced by a hard deadline (timeout + 250 ms).
/// Abandoned probe calls are capped. Failures caused by system sleep are not counted as loss.</item>
/// <item><b>Lifecycle.</b> One session at a time. <see cref="StopAsync"/> returns only once every loop,
/// request, timer and token source is finished; cancelled requests are never counted as loss.</item>
/// <item><b>Network changes.</b> Disconnection pauses the probes (no samples are produced);
/// reconnection or a configuration change starts a new context with fresh statistics.</item>
/// </list>
/// Independent of Windows and WPF.
/// <para>
/// Phase 6.4: the engine is a Pulse Core consumer (three leases, "classic:gateway / internet / dns"). With the shared
/// application core, a Classic probe and an IP instance measuring the same thing share one stream (one send per slot);
/// Start / Stop still only concern these three consumers. The constructors without a core create a private one.
/// </para>
/// </remarks>
public sealed class MonitoringEngine : IAsyncDisposable
{
    private static readonly ProbeKind[] AllKinds = [ProbeKind.Gateway, ProbeKind.Internet, ProbeKind.Dns];

    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly Lock _gate = new();
    private readonly IReadOnlyDictionary<ProbeKind, IProbe> _probes;
    private readonly INetworkStateSource _network;
    private readonly IMonotonicClock _clock;
    private readonly IPowerEventSource? _power;
    private readonly PulseCore _core;
    private readonly bool _ownsCore;

    private Session? _session;
    private Session? _lastSession;
    private bool _disposed;

    public MonitoringEngine(IEnumerable<IProbe> probes, INetworkStateSource network)
        : this(probes, network, TimeProvider.System)
    {
    }

    public MonitoringEngine(IEnumerable<IProbe> probes, INetworkStateSource network, TimeProvider timeProvider)
        : this(probes, network, timeProvider, power: null)
    {
    }

    /// <param name="probes">One probe per kind.</param>
    /// <param name="network">Selected adapter state.</param>
    /// <param name="timeProvider">Clock and timers.</param>
    /// <param name="power">Optional native suspend/resume notifications.</param>
    public MonitoringEngine(IEnumerable<IProbe> probes, INetworkStateSource network, TimeProvider timeProvider, IPowerEventSource? power)
    {
        ArgumentNullException.ThrowIfNull(probes);
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var map = new Dictionary<ProbeKind, IProbe>();
        foreach (var probe in probes)
        {
            if (!map.TryAdd(probe.Kind, probe))
            {
                throw new ArgumentException($"More than one probe registered for {probe.Kind}.", nameof(probes));
            }
        }

        foreach (var kind in AllKinds)
        {
            if (!map.ContainsKey(kind))
            {
                throw new ArgumentException($"No probe registered for {kind}.", nameof(probes));
            }
        }

        _probes = map;
        _network = network;
        _clock = new TimeProviderMonotonicClock(timeProvider);
        _power = power;
        _core = new PulseCore(_clock, timeProvider);
        _ownsCore = true;
    }

    /// <summary>
    /// Phase 6.4: Classic monitoring on the application's Pulse Core. <paramref name="transports"/> gives the transport of
    /// each probe kind (the same ICMP transport for Gateway and Internet lets them share streams with other consumers).
    /// The engine uses the core's clock, so sample timestamps and <see cref="Now"/> share one time base.
    /// </summary>
    public MonitoringEngine(PulseCore core, IReadOnlyDictionary<ProbeKind, IProbe> transports, INetworkStateSource network, IPowerEventSource? power = null)
    {
        ArgumentNullException.ThrowIfNull(core);
        ArgumentNullException.ThrowIfNull(transports);
        ArgumentNullException.ThrowIfNull(network);
        foreach (var kind in AllKinds)
        {
            if (!transports.ContainsKey(kind))
            {
                throw new ArgumentException($"No transport registered for {kind}.", nameof(transports));
            }
        }

        _probes = transports;
        _network = network;
        _clock = core.Clock;
        _power = power;
        _core = core;
        _ownsCore = false;
    }

    /// <summary>The Pulse Core this engine's probes go through.</summary>
    public PulseCore Core => _core;

    /// <summary>Raised for session and context transitions. Handler exceptions are swallowed.</summary>
    public event EventHandler<MonitoringEvent>? EventRaised;

    public MonitoringState State
    {
        get
        {
            lock (_gate)
            {
                return _session is null ? MonitoringState.Stopped : MonitoringState.Running;
            }
        }
    }

    /// <summary>
    /// Starts a session with the given settings. Returns false if a session is already running
    /// (sessions never overlap). Throws <see cref="ArgumentException"/> on invalid settings.
    /// </summary>
    public async Task<bool> StartAsync(MonitoringSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var errors = settings.Validate();
        if (errors.Count > 0)
        {
            throw new ArgumentException("Invalid monitoring settings: " + string.Join(" ", errors), nameof(settings));
        }

        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        Session session;
        List<MonitoringEvent> events;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            lock (_gate)
            {
                if (_session is not null)
                {
                    return false;
                }
            }

            session = new Session(settings, _clock.Elapsed);
            foreach (var kind in AllKinds)
            {
                if (IsEnabled(settings, kind))
                {
                    var interval = kind == ProbeKind.Dns ? settings.DnsInterval : settings.IcmpInterval;
                    session.Runners[kind] = new ProbeRunner(
                        _core, _probes[kind], kind, interval, settings.ProbeTimeout, settings.StatisticsWindow,
                        _clock, e => Raise([e]), explicitAdapter: settings.SelectedAdapterId is not null);
                }
            }

            events = [new MonitoringEvent(MonitoringEventKind.SessionStarted, _clock.UtcNow)];

            // Subscribe before reading the current state so no change can be missed.
            _network.StateChanged += OnNetworkStateChanged;
            if (_power is not null)
            {
                _power.PowerChanged += OnPowerChanged;
            }

            lock (_gate)
            {
                _session = session;
            }

            events.AddRange(ApplyNetworkState(session, _network.Current));
            foreach (var runner in session.Runners.Values)
            {
                runner.Start();
            }
        }
        finally
        {
            _lifecycle.Release();
        }

        Raise(events);
        return true;
    }

    /// <summary>
    /// Stops the session and waits for every loop and in-flight request to finish.
    /// In-flight requests are recorded as cancelled, not lost. Idempotent.
    /// </summary>
    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            Session? session;
            lock (_gate)
            {
                session = _session;
            }

            if (session is null)
            {
                return;
            }

            _network.StateChanged -= OnNetworkStateChanged;
            if (_power is not null)
            {
                _power.PowerChanged -= OnPowerChanged;
            }

            session.Cancel();
            await Task.WhenAll(session.Runners.Values.Select(r => r.StopAsync())).ConfigureAwait(false);
            session.StoppedAt = _clock.Elapsed;
            session.DisposeTokenSource();

            lock (_gate)
            {
                _session = null;
                _lastSession = session;
            }
        }
        finally
        {
            _lifecycle.Release();
        }

        Raise([new MonitoringEvent(MonitoringEventKind.SessionStopped, _clock.UtcNow)]);
    }

    /// <summary>
    /// Controlled restart with new settings: stops the current session (in-flight requests cancelled,
    /// never counted as loss), then starts a new one. Every probe gets a new context, so statistics
    /// measured with the old settings are never mixed with the new ones.
    /// </summary>
    public async Task<bool> RestartAsync(MonitoringSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var errors = settings.Validate();
        if (errors.Count > 0)
        {
            throw new ArgumentException("Invalid monitoring settings: " + string.Join(" ", errors), nameof(settings));
        }

        await StopAsync().ConfigureAwait(false);
        return await StartAsync(settings, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Monotonic time of the engine clock (the time base of sample timestamps).</summary>
    public TimeSpan Now => _clock.Elapsed;

    /// <summary>
    /// New finalized samples of one probe for the chart (see <see cref="SampleBatch"/>).
    /// Read-only; never triggers a probe.
    /// </summary>
    public SampleBatch GetSamplesAfter(ProbeKind kind, Guid? contextId, long afterSequence)
    {
        Session? session;
        lock (_gate)
        {
            session = _session ?? _lastSession;
        }

        return session is not null && session.Runners.TryGetValue(kind, out var runner)
            ? runner.GetSamplesAfter(contextId, afterSequence)
            : SampleBatch.Empty;
    }

    /// <summary>Settings of the running (or last) session; null if monitoring never started.</summary>
    public MonitoringSettings? CurrentSettings
    {
        get
        {
            lock (_gate)
            {
                return (_session ?? _lastSession)?.Settings;
            }
        }
    }

    public MonitoringSnapshot GetSnapshot()
    {
        Session? session;
        bool running;
        lock (_gate)
        {
            running = _session is not null;
            session = _session ?? _lastSession;
        }

        var probes = new Dictionary<ProbeKind, ProbeSnapshot>();
        foreach (var kind in AllKinds)
        {
            if (session is not null && session.Runners.TryGetValue(kind, out var runner))
            {
                probes[kind] = runner.GetSnapshot();
            }
            else
            {
                probes[kind] = new ProbeSnapshot
                {
                    Kind = kind,
                    Status = session is not null && !IsEnabled(session.Settings, kind) ? ProbeRunStatus.Disabled : ProbeRunStatus.Stopped,
                    IdleReason = ProbeIdleReason.None,
                    Statistics = null,
                    StatisticsFromEndedContext = false,
                    StatisticsEndedAtUtc = null,
                    ContextsStarted = 0,
                    MissedSlots = 0,
                    AbandonedAttempts = 0,
                    AbandonedStillRunning = 0,
                    SendingSuspended = false,
                    ProbeExceptions = 0,
                    SuspendedAttempts = 0,
                };
            }
        }

        var duration = session is null
            ? TimeSpan.Zero
            : (session.StoppedAt ?? _clock.Elapsed) - session.StartedAt;

        return new MonitoringSnapshot
        {
            State = running ? MonitoringState.Running : MonitoringState.Stopped,
            SessionStartedAt = session?.StartedAt,
            SessionDuration = duration,
            Probes = probes,
        };
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }
        finally
        {
            _lifecycle.Release();
        }

        if (_ownsCore)
        {
            await _core.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static bool IsEnabled(MonitoringSettings settings, ProbeKind kind) => kind switch
    {
        ProbeKind.Gateway => settings.GatewayProbeEnabled,
        ProbeKind.Internet => settings.InternetProbeEnabled,
        ProbeKind.Dns => settings.DnsProbeEnabled,
        _ => false,
    };

    private void OnNetworkStateChanged(object? sender, NetworkState state)
    {
        Session? session;
        lock (_gate)
        {
            session = _session;
        }

        if (session is null || state is null)
        {
            return;
        }

        Raise(ApplyNetworkState(session, state));
    }

    private void OnPowerChanged(object? sender, PowerEvent power)
    {
        Session? session;
        lock (_gate)
        {
            session = _session;
        }

        if (session is null)
        {
            return;
        }

        if (power == PowerEvent.Suspending)
        {
            Raise([new MonitoringEvent(MonitoringEventKind.SystemSuspending, _clock.UtcNow)]);
            return;
        }

        // Resumed: everything measured before the sleep is history. Start fresh contexts.
        var events = new List<MonitoringEvent> { new(MonitoringEventKind.SystemResumed, _clock.UtcNow) };
        events.AddRange(ApplyNetworkState(session, _network.Current, forceNewContexts: true));
        Raise(events);
    }

    private static List<MonitoringEvent> ApplyNetworkState(Session session, NetworkState state, bool forceNewContexts = false)
    {
        var events = new List<MonitoringEvent>();
        lock (session.ApplyGate)
        {
            // A reconnection (or an OS resume) always starts new contexts, even to identical targets.
            var reconnected = forceNewContexts || (state.IsConnected && session.LastConnected == false);
            session.LastConnected = state.IsConnected;

            foreach (var runner in session.Runners.Values)
            {
                var resolution = ProbeTargetResolver.Resolve(runner.Kind, state, session.Settings);
                events.AddRange(runner.ApplyTarget(resolution, forceNewContext: reconnected));
            }
        }

        return events;
    }

    private void Raise(IEnumerable<MonitoringEvent> events)
    {
        var handler = EventRaised;
        if (handler is null)
        {
            return;
        }

        foreach (var e in events)
        {
            try
            {
                handler(this, e);
            }
            catch (Exception)
            {
                // A faulty subscriber must never break monitoring.
            }
        }
    }

    private sealed class Session
    {
        private readonly CancellationTokenSource _cts = new();

        public Session(MonitoringSettings settings, TimeSpan startedAt)
        {
            Settings = settings;
            StartedAt = startedAt;
            Token = _cts.Token;
        }

        public MonitoringSettings Settings { get; }

        public TimeSpan StartedAt { get; }

        public TimeSpan? StoppedAt { get; set; }

        public CancellationToken Token { get; }

        public Dictionary<ProbeKind, ProbeRunner> Runners { get; } = [];

        /// <summary>Serialises network-state application for this session.</summary>
        public object ApplyGate { get; } = new();

        public bool? LastConnected { get; set; }

        public void Cancel() => _cts.Cancel();

        public void DisposeTokenSource() => _cts.Dispose();
    }
}
