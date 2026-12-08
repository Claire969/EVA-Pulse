using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Statistics;

namespace EvaPulse.Core.Pulse;

/// <summary>
/// One consumer's view of a shared stream: its own session boundary, running totals, consecutive counts and rolling
/// window over the stream's single bounded raw history (no second long-term buffer). Thread-safe; reading it never
/// sends anything. After the lease is released the view is frozen (pending requests count as cancelled for it).
/// </summary>
public sealed class PulseConsumerView
{
    private readonly Lock _gate = new();
    private readonly IMonotonicClock _clock;
    private readonly HashSet<long> _pending = [];
    private readonly List<(long From, long To)> _excluded = [];

    private PulseStream? _stream;
    private StatisticsEngine? _statistics;
    private long _firstSequence;
    private long? _lastSequence;
    private TimeSpan _joinedAt;
    private bool _released;
    private long? _lastBucket;

    private LatencyAccumulator _session = new();
    private long _sent;
    private long _cancelled;
    private long _excludedCount;
    private ProbeResult? _latest;
    private int _consecutiveFailures;
    private int _consecutiveNoResponse;
    private int _consecutiveLocalErrors;
    private bool _containsSimulated;

    private Baseline _baseline;
    private PulseViewCounters? _frozen;

    internal PulseConsumerView(PulseSubscription subscription, IMonotonicClock clock)
    {
        Subscription = subscription;
        _clock = clock;
    }

    /// <summary>The consumer's current request (cadence, window, policy, route requirement).</summary>
    public PulseSubscription Subscription { get; internal set; }

    public string ConsumerId => Subscription.ConsumerId;

    /// <summary>This consumer's own pause.</summary>
    public bool IsPaused
    {
        get => Volatile.Read(ref _isPaused);
        internal set => Volatile.Write(ref _isPaused, value);
    }

    private bool _isPaused;

    /// <summary>The lease was released: frozen.</summary>
    public bool IsReleased
    {
        get
        {
            lock (_gate)
            {
                return _released;
            }
        }
    }

    /// <summary>Measurement context of the stream (shared by every consumer of the stream; renewed on resume).</summary>
    public MonitoringContext? Context
    {
        get
        {
            lock (_gate)
            {
                return _statistics?.Context;
            }
        }
    }

    /// <summary>Monotonic time this consumer's session started (join or context renewal).</summary>
    public TimeSpan StartedAt
    {
        get
        {
            lock (_gate)
            {
                return _joinedAt;
            }
        }
    }

    /// <summary>Stream id (for the manager), or null before binding.</summary>
    public string? StreamId => _stream?.Id;

    /// <summary>Last route check of the stream.</summary>
    public RouteCheck Route => _stream?.Route ?? RouteCheck.NotChecked;

    /// <summary>Effective cadence of the shared stream (may be faster than requested; see the cadence policy).</summary>
    public TimeSpan? EffectiveInterval => _stream?.EffectiveInterval;

    /// <summary>Stream events (schedule gaps, context renewals). Raised on the scheduler or a pool thread.</summary>
    public event EventHandler<PulseStreamEvent>? StreamEvent;

    // ----- Stream callbacks -------------------------------------------------------------------------------------

    internal void Bind(PulseStream stream, StatisticsEngine statistics, long firstSequence)
    {
        var skipped = statistics.GetSnapshot().Skipped;
        lock (_gate)
        {
            _stream = stream;
            _baseline = new Baseline(stream.MissedSlots, stream.AbandonedAttempts, stream.TransportExceptions, stream.SuspendedAttempts, stream.RouteRefusals, skipped);
            ResetUnderLock(statistics, firstSequence);
        }
    }

    internal void Rebase(StatisticsEngine statistics, long firstSequence)
    {
        lock (_gate)
        {
            if (!_released)
            {
                _cancelled += _pending.Count; // in flight in the ended context: cancelled, never loss
                ResetUnderLock(statistics, firstSequence);
                _baseline = _baseline with { Skipped = 0 };
            }
        }
    }

    private void ResetUnderLock(StatisticsEngine statistics, long firstSequence)
    {
        _statistics = statistics;
        _firstSequence = firstSequence;
        _joinedAt = _clock.Elapsed;
        _pending.Clear();
        _excluded.Clear();
        _session = new LatencyAccumulator();
        _sent = _cancelled = _excludedCount = 0;
        _latest = null;
        _consecutiveFailures = _consecutiveNoResponse = _consecutiveLocalErrors = 0;
        _containsSimulated = false;
        _lastBucket = null;
    }

    internal void Release()
    {
        var counters = Counters;
        lock (_gate)
        {
            if (_released)
            {
                return;
            }

            _frozen = counters with { AbandonedStillRunning = 0, SendingSuspended = false };
            _released = true;
            _cancelled += _pending.Count; // still in flight when released: cancelled for this consumer, never loss
            _pending.Clear();
            _lastSequence = _firstSequence + _sent + _excludedCount - 1;
        }
    }

    internal void OnSent(long sequence, TimeSpan sentAt, RouteVerdict verdict, TimeSpan streamCadence)
    {
        lock (_gate)
        {
            if (_released || sequence < _firstSequence)
            {
                return;
            }

            if (IsPaused)
            {
                // 6.4.1-fix3: a paused consumer receives nothing, even while other consumers keep the shared stream
                // running (no isolated samples on its chart, no statistics while paused).
                Exclude(sequence);
                return;
            }

            if (Subscription.Route == PulseRouteRequirement.InterfaceConstrained && verdict is not (RouteVerdict.Matched or RouteVerdict.NotChecked))
            {
                Exclude(sequence); // sent for other consumers through an unverified path: not this consumer's measurement
                return;
            }

            // Decimate only while the stream is faster than this consumer: at equal cadence a late slot followed by an
            // on-time one could share a bucket, and dropping a real sample there would change existing behaviour.
            if (Subscription.CadencePolicy == PulseCadencePolicy.FirstPerInterval)
            {
                var bucket = Bucket(sentAt);
                if (bucket == _lastBucket && streamCadence > TimeSpan.Zero && streamCadence < Subscription.Interval)
                {
                    Exclude(sequence); // decided on send time only, never on the outcome
                    return;
                }

                _lastBucket = bucket;
            }

            _pending.Add(sequence);
            _sent++;
        }
    }

    internal void OnFinalized(FinalizedSample sample, ProbeResult result)
    {
        lock (_gate)
        {
            if (_released || !_pending.Remove(sample.SequenceNumber))
            {
                return;
            }

            _session.Add(sample);
            if (result.Origin == SampleOrigin.Simulated)
            {
                _containsSimulated = true;
            }

            if (_latest is null || result.SequenceNumber > _latest.SequenceNumber)
            {
                _latest = result;
            }

            _consecutiveFailures = result.Outcome.IsSuccess() ? 0 : _consecutiveFailures + 1;
            _consecutiveNoResponse = result.Outcome.IsTargetResponse() ? 0 : _consecutiveNoResponse + 1;
            _consecutiveLocalErrors = result.Outcome == ProbeOutcome.LocalError ? _consecutiveLocalErrors + 1 : 0;
        }
    }

    /// <summary>Phase 6.4.1: cheap per-consumer summary for the manager (no statistics recomputation).</summary>
    internal (long Samples, long Excluded, ProbeResult? Latest) Brief()
    {
        lock (_gate)
        {
            return (_sent, _excludedCount, _latest);
        }
    }

    internal void OnCancelled(long sequence)
    {
        lock (_gate)
        {
            if (!_released && _pending.Remove(sequence))
            {
                _cancelled++;
            }
        }
    }

    internal void RaiseStreamEvent(PulseStreamEvent e)
    {
        if (IsReleased)
        {
            return;
        }

        try
        {
            StreamEvent?.Invoke(this, e);
        }
        catch (Exception)
        {
            // A faulty consumer must never break the stream.
        }
    }

    private void Exclude(long sequence)
    {
        _excludedCount++;
        if (_excluded.Count > 0 && _excluded[^1].To == sequence - 1)
        {
            _excluded[^1] = (_excluded[^1].From, sequence);
        }
        else
        {
            _excluded.Add((sequence, sequence));
            if (_excluded.Count > 4096)
            {
                _excluded.RemoveAt(0); // bounded: the oldest ranges are older than any retained sample in practice
            }
        }
    }

    private long Bucket(TimeSpan sentAt) =>
        Math.Max(0, (sentAt - _joinedAt).Ticks) / Math.Max(1, Subscription.Interval.Ticks);

    // ----- Reading ----------------------------------------------------------------------------------------------

    /// <summary>Stream counters since this consumer joined (frozen once released).</summary>
    public PulseViewCounters Counters
    {
        get
        {
            Baseline baseline;
            PulseStream? stream;
            lock (_gate)
            {
                if (_frozen is { } frozen)
                {
                    return frozen;
                }

                baseline = _baseline;
                stream = _stream;
            }

            return stream is null
                ? new PulseViewCounters(0, 0, 0, 0, 0, 0, false)
                : new PulseViewCounters(
                    stream.MissedSlots - baseline.Missed,
                    stream.AbandonedAttempts - baseline.Abandoned,
                    stream.TransportExceptions - baseline.Exceptions,
                    stream.SuspendedAttempts - baseline.Suspended,
                    stream.RouteRefusals - baseline.RouteRefusals,
                    stream.AbandonedStillRunning,
                    stream.SendingSuspended);
        }
    }

    /// <summary>
    /// Statistics of this consumer: session totals since it joined (or since the last context renewal), rolling figures
    /// over its own window, recomputed from the shared history with the same selection rules.
    /// </summary>
    public StatisticsSnapshot? GetStatistics()
    {
        Copy copy;
        lock (_gate)
        {
            if (_statistics is null)
            {
                return null;
            }

            copy = new Copy(
                _statistics, _firstSequence, _lastSequence, _joinedAt, _session.ToStatistics(), _sent, _cancelled, _pending.Count,
                _latest, _consecutiveFailures, _consecutiveNoResponse, _consecutiveLocalErrors, _containsSimulated, [.. _excluded], _baseline.Skipped);
        }

        var now = _clock.Elapsed;
        var window = Subscription.StatisticsWindow;
        var cutoff = now - window;
        var streamSnapshot = copy.Statistics.GetSnapshot();
        var oldest = copy.Statistics.OldestRetainedSentAt;
        return new StatisticsSnapshot
        {
            Context = copy.Statistics.Context,
            StartedAt = copy.JoinedAt,
            TakenAt = now,
            Session = copy.Session,
            Rolling = Rolling(copy, cutoff),
            RollingWindow = window,
            RollingWindowTruncated = oldest is { } o && o > cutoff && o > copy.JoinedAt,
            Sent = copy.Sent,
            Pending = copy.Pending,
            AwaitingOrdering = 0,
            Cancelled = copy.Cancelled,
            Skipped = Math.Max(0, streamSnapshot.Skipped - copy.SkippedBaseline),
            Rejected = 0,
            Latest = copy.Latest,
            ConsecutiveFailures = copy.ConsecutiveFailures,
            ConsecutiveNoResponse = copy.ConsecutiveNoResponse,
            ConsecutiveLocalErrors = copy.ConsecutiveLocalErrors,
            ContainsSimulatedSamples = copy.ContainsSimulated,
        };
    }

    /// <summary>
    /// Finalized samples of this consumer after <paramref name="afterSequence"/> (same selection as its statistics). A
    /// different <paramref name="contextId"/> returns every retained sample of the current context (new chart segment).
    /// </summary>
    public SampleBatch GetSamplesAfter(Guid? contextId, long afterSequence)
    {
        StatisticsEngine? statistics;
        long first;
        long? last;
        TimeSpan joined;
        (long From, long To)[] excluded;
        lock (_gate)
        {
            statistics = _statistics;
            first = _firstSequence;
            last = _lastSequence;
            joined = _joinedAt;
            excluded = [.. _excluded];
        }

        if (statistics is null)
        {
            return SampleBatch.Empty;
        }

        var after = statistics.Context.Id == contextId ? afterSequence : 0;
        var samples = statistics.GetSamplesAfter(Math.Max(after, first - 1))
            .Where(s => Selected(s, first, last, joined, excluded))
            .ToList();
        return new SampleBatch(statistics.Context.Id, samples);
    }

    private ProbeStatistics Rolling(Copy copy, TimeSpan cutoff)
    {
        var interval = Subscription.Interval;
        var since = copy.JoinedAt > cutoff - interval ? copy.JoinedAt : cutoff - interval;
        var rolling = new LatencyAccumulator();
        foreach (var sample in copy.Statistics.GetSamplesSince(since))
        {
            if (sample.SentAt >= cutoff && Selected(sample, copy.First, copy.Last, copy.JoinedAt, copy.Excluded))
            {
                rolling.Add(sample);
            }
        }

        return rolling.ToStatistics();
    }

    /// <summary>
    /// Same selection as at send time: within this consumer's sequences, not route-excluded, and (decimated policy) not
    /// excluded by the interval-bucket rule (exclusions are recorded at send time, so the replay is exact).
    /// </summary>
    private static bool Selected(FinalizedSample sample, long first, long? last, TimeSpan joined, (long From, long To)[] excluded)
    {
        if (sample.SequenceNumber < first || (last is { } l && sample.SequenceNumber > l) || sample.SentAt < joined)
        {
            return false;
        }

        foreach (var (from, to) in excluded)
        {
            if (sample.SequenceNumber >= from && sample.SequenceNumber <= to)
            {
                return false;
            }
        }

        return true;
    }

    private readonly record struct Baseline(long Missed, long Abandoned, long Exceptions, long Suspended, long RouteRefusals, long Skipped);

    private sealed record Copy(
        StatisticsEngine Statistics,
        long First,
        long? Last,
        TimeSpan JoinedAt,
        ProbeStatistics Session,
        long Sent,
        long Cancelled,
        int Pending,
        ProbeResult? Latest,
        int ConsecutiveFailures,
        int ConsecutiveNoResponse,
        int ConsecutiveLocalErrors,
        bool ContainsSimulated,
        (long From, long To)[] Excluded,
        long SkippedBaseline);
}

/// <summary>Stream counters seen by one consumer.</summary>
/// <param name="MissedSlots">Schedule slots skipped because the scheduler was late (sleep, load). Not loss.</param>
/// <param name="AbandonedAttempts">Transport calls cut off by the hard deadline (recorded as timeouts).</param>
/// <param name="TransportExceptions">Transport failures (recorded as local errors, not loss).</param>
/// <param name="SuspendedAttempts">Failures reclassified as cancelled because the computer slept.</param>
/// <param name="RouteRefusals">Slots not sent because every active consumer required a route that is not verified.</param>
/// <param name="AbandonedStillRunning">Abandoned transport calls that have not returned yet.</param>
/// <param name="SendingSuspended">The abandoned-call limit is reached: slots are skipped.</param>
public sealed record PulseViewCounters(
    long MissedSlots,
    long AbandonedAttempts,
    long TransportExceptions,
    long SuspendedAttempts,
    long RouteRefusals,
    int AbandonedStillRunning,
    bool SendingSuspended);
