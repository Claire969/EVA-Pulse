using EvaPulse.Core.Pulse;
using EvaPulse.Core.Statistics;

namespace EvaPulse.Presentation.Probes;

/// <summary>What one <see cref="PulseProbeConsumer.Read"/> returned.</summary>
/// <param name="NewMeasurement">First read of a subscription, or the subscription now reads a different stream (target, source, interface or protocol changed): earlier figures belong to another measurement.</param>
/// <param name="NewContext">The stream started a new measurement context (renewal); false on the first read of a measurement.</param>
/// <param name="ContextId">The context the samples belong to.</param>
/// <param name="Samples">Samples attributed to this consumer since the previous read, in order (each delivered once).</param>
public sealed record ProbeConsumerRead(bool NewMeasurement, bool NewContext, Guid? ContextId, IReadOnlyList<FinalizedSample> Samples)
{
    public static readonly ProbeConsumerRead None = new(false, false, null, []);
}

/// <summary>
/// One Pulse Core consumer owned by a module (an IP instance ping, a Pulsator probe…): the lease lifecycle (subscribe,
/// update, pause / resume, release), a sample cursor that delivers each attributed sample once and detects new
/// measurements and contexts, and the shared state / route descriptions. It never sends anything itself: Pulse Core
/// does, with its pause precedence, cadence policy, route constraint and in-flight safeguards.
/// </summary>
/// <remarks>Not thread-safe: driven from the UI tick of its owner.</remarks>
public sealed class PulseProbeConsumer : IDisposable
{
    private readonly PulseCore _core;
    private PulseLease? _lease;
    private PulseConsumerView? _view;
    private Guid? _context;
    private long _cursor;

    public PulseProbeConsumer(PulseCore core)
    {
        _core = core ?? throw new ArgumentNullException(nameof(core));
    }

    /// <summary>A lease is held (the consumer is subscribed, possibly paused).</summary>
    public bool IsSubscribed => _lease is not null;

    public PulseLease? Lease => _lease;

    /// <summary>The consumer's view of its current stream (null when not subscribed).</summary>
    public PulseConsumerView? View => _view;

    public PulseConsumerState State => _lease?.State ?? PulseConsumerState.Released;

    public RouteVerdict RouteVerdict => _view?.Route.Verdict ?? RouteVerdict.NotChecked;

    /// <summary>
    /// Subscribes or updates to <paramref name="wanted"/> (a changed definition is a new stream: <see cref="Read"/> then
    /// reports a new measurement) and applies the consumer's own pause. Null releases. Returns null on success, or the
    /// reason the engine refused the request (the lease is then released: nothing is sent, nothing is counted).
    /// </summary>
    public string? Sync(PulseSubscription? wanted, bool paused = false)
    {
        if (wanted is null)
        {
            Release();
            return null;
        }

        try
        {
            if (_lease is null)
            {
                _lease = _core.Subscribe(wanted);
            }
            else if (_lease.Subscription != wanted)
            {
                _lease.Update(wanted);
            }

            if (paused != _lease.IsPaused)
            {
                if (paused)
                {
                    _lease.Pause();
                }
                else
                {
                    _lease.Resume();
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ObjectDisposedException)
        {
            Release();
            return ex.Message;
        }
    }

    /// <summary>Reads what was attributed since the previous read (nothing when not subscribed).</summary>
    public ProbeConsumerRead Read()
    {
        if (_lease is not { } lease)
        {
            return ProbeConsumerRead.None;
        }

        var newMeasurement = false;
        var view = lease.View;
        if (!ReferenceEquals(view, _view))
        {
            newMeasurement = true; // first read of a subscription, or a different stream
            _view = view;
            _context = null;
            _cursor = 0;
        }

        var batch = view.GetSamplesAfter(_context, _cursor);
        var newContext = false;
        if (batch.ContextId != _context)
        {
            newContext = _context is not null;
            _context = batch.ContextId;
            _cursor = 0;
        }

        foreach (var sample in batch.Samples)
        {
            _cursor = Math.Max(_cursor, sample.SequenceNumber);
        }

        return new ProbeConsumerRead(newMeasurement, newContext, _context, batch.Samples);
    }

    /// <summary>Statistics of the current measurement (null when not subscribed).</summary>
    public StatisticsSnapshot? Statistics() => _view?.GetStatistics() ?? _lease?.View.GetStatistics();

    /// <summary>Releases the lease (fire and forget: the core drains in the background). True when one was held.</summary>
    public bool Release()
    {
        if (_lease is not { } lease)
        {
            return false;
        }

        _lease = null;
        _view = null;
        _context = null;
        _cursor = 0;
        _ = lease.ReleaseAsync();
        return true;
    }

    public void Dispose() => Release();

    // ----- Shared descriptions (English UI) -------------------------------------------------------------------------

    /// <summary>Nothing is sent for this consumer because of its route (null otherwise).</summary>
    public static string? RouteRefusal(PulseConsumerState state) => state switch
    {
        PulseConsumerState.RouteMismatch => "route mismatch: Windows would send these requests through another interface, so nothing is sent for this instance until the route leaves through it.",
        PulseConsumerState.RouteUnavailable => "no route from this interface's address to the target: nothing is sent.",
        _ => null,
    };

    /// <summary>The consumer receives nothing for now: Pulse Core paused, stream suspended, or its own pause.</summary>
    public static bool IsWaiting(PulseConsumerState state) => state is PulseConsumerState.Waiting or PulseConsumerState.Paused;

    public static string RouteText(RouteVerdict verdict) => verdict switch
    {
        RouteVerdict.Matched => "route check matches this interface",
        RouteVerdict.Mismatch => "route mismatch: nothing sent",
        RouteVerdict.Unavailable => "route unavailable: nothing sent",
        _ => "route not checked yet",
    };
}
