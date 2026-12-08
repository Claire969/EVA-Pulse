using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Collections;
using EvaPulse.Core.Models;

namespace EvaPulse.Core.Statistics;

/// <summary>Result of <see cref="StatisticsEngine.RecordResult"/>.</summary>
public enum RecordStatus
{
    /// <summary>The result was accepted (it may be held until earlier requests complete).</summary>
    Accepted,

    /// <summary>The result belongs to another monitoring context and was ignored.</summary>
    ForeignContext,

    /// <summary>The sequence number was never registered as sent.</summary>
    UnknownSequence,

    /// <summary>A result for this sequence number was already recorded.</summary>
    Duplicate,
}

/// <summary>
/// Phase 6.4: notified (inside the engine's lock, in send order for finalized samples) so Pulse Core consumer views can
/// keep their own running totals over one shared sample buffer. Must be fast and must not call back into the engine.
/// </summary>
internal interface IStatisticsObserver
{
    void OnSent(long sequenceNumber, TimeSpan sentAt);

    void OnFinalized(FinalizedSample sample, ProbeResult result);

    void OnCancelled(long sequenceNumber);
}

/// <summary>
/// Thread-safe statistics for one probe in one <see cref="MonitoringContext"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Lifecycle.</b> Call <see cref="TryRegisterSent"/> when a request is sent, then exactly one
/// <see cref="RecordResult"/> for it (success, failure or <see cref="ProbeOutcome.Cancelled"/>).
/// <see cref="CancelAllPending"/> cancels whatever is still in flight on Stop.
/// </para>
/// <para>
/// <b>Out-of-order responses.</b> Requests overlap when the timeout exceeds the interval, so
/// request #5 can succeed before request #4 times out. Results are therefore buffered and
/// applied to the statistics strictly in sequence (send) order, as soon as every earlier
/// request has completed or been cancelled. This keeps jitter and consecutive-failure counts
/// correct. <see cref="StatisticsSnapshot.Latest"/> is updated immediately.
/// </para>
/// <para>
/// <b>Session vs rolling.</b> Session statistics are cumulative running totals and never depend on
/// the bounded sample buffer. Rolling statistics are recomputed from the buffer for the configured window.
/// </para>
/// <para>
/// <b>Context isolation.</b> An engine belongs to exactly one context. Results carrying another
/// context ID are rejected. A new adapter/target/source means a new engine.
/// </para>
/// </remarks>
public sealed class StatisticsEngine
{
    private readonly Lock _gate = new();
    private readonly IMonotonicClock _clock;
    private readonly StatisticsOptions _options;
    private readonly RingBuffer<FinalizedSample> _samples;
    private readonly SortedDictionary<long, TimeSpan> _inFlight = new();
    private readonly SortedDictionary<long, ProbeResult> _awaiting = new();
    private readonly LatencyAccumulator _session = new();

    private long _lastRegisteredSequence;
    private long _sent;
    private long _cancelled;
    private long _skipped;
    private long _rejected;
    private ProbeResult? _latest;
    private int _consecutiveFailures;
    private int _consecutiveNoResponse;
    private int _consecutiveLocalErrors;
    private bool _containsSimulated;
    private TimeSpan? _lastEvictedSentAt;

    public StatisticsEngine(MonitoringContext context, StatisticsOptions options, IMonotonicClock clock)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        options.Validate();

        Context = context;
        _options = options;
        _clock = clock;
        _samples = new RingBuffer<FinalizedSample>(options.SampleCapacity);
        StartedAt = clock.Elapsed;
    }

    public MonitoringContext Context { get; }

    public TimeSpan StartedAt { get; }

    /// <summary>Phase 6.4: Pulse Core stream observer (null for standalone use).</summary>
    internal IStatisticsObserver? Observer { get; set; }

    /// <summary>Phase 6.4: oldest send time still retained, or null when empty.</summary>
    internal TimeSpan? OldestRetainedSentAt
    {
        get
        {
            lock (_gate)
            {
                return _samples.Count == 0 ? null : _samples[0].SentAt;
            }
        }
    }

    /// <summary>
    /// Registers a request about to be sent. Returns false — and counts a skipped slot —
    /// when the in-flight limit is reached: the caller must then not send the request.
    /// Sequence numbers must be strictly increasing.
    /// </summary>
    public bool TryRegisterSent(long sequenceNumber, TimeSpan sentAt)
    {
        lock (_gate)
        {
            if (sequenceNumber <= _lastRegisteredSequence)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(sequenceNumber),
                    sequenceNumber,
                    $"Sequence numbers must be strictly increasing (last: {_lastRegisteredSequence}).");
            }

            if (_inFlight.Count + _awaiting.Count >= _options.MaxOutstandingRequests)
            {
                _skipped++;
                return false;
            }

            _inFlight.Add(sequenceNumber, sentAt);
            _lastRegisteredSequence = sequenceNumber;
            _sent++;
            Observer?.OnSent(sequenceNumber, sentAt);
            return true;
        }
    }

    /// <summary>
    /// Counts a schedule slot that was deliberately not sent (for example while a misbehaving probe
    /// implementation still holds abandoned calls). Not a sent request and not loss.
    /// </summary>
    public void RecordSkippedSlot()
    {
        lock (_gate)
        {
            _skipped++;
        }
    }

    /// <summary>Records the final result of a registered request.</summary>
    public RecordStatus RecordResult(ProbeResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        lock (_gate)
        {
            if (result.ContextId != Context.Id)
            {
                _rejected++;
                return RecordStatus.ForeignContext;
            }

            if (!_inFlight.Remove(result.SequenceNumber))
            {
                _rejected++;
                return result.SequenceNumber <= _lastRegisteredSequence
                    ? RecordStatus.Duplicate
                    : RecordStatus.UnknownSequence;
            }

            if (result.Outcome == ProbeOutcome.Cancelled)
            {
                _cancelled++;
                Observer?.OnCancelled(result.SequenceNumber);
            }
            else
            {
                if (result.Origin == SampleOrigin.Simulated)
                {
                    _containsSimulated = true;
                }

                if (_latest is null || result.SequenceNumber > _latest.SequenceNumber)
                {
                    _latest = result;
                }

                _awaiting.Add(result.SequenceNumber, result);
            }

            FinalizeReadyResults();
            return RecordStatus.Accepted;
        }
    }

    /// <summary>
    /// Cancels every request still in flight (Stop, adapter change). Cancelled requests are
    /// not failures. Returns the number of requests cancelled.
    /// </summary>
    public int CancelAllPending()
    {
        lock (_gate)
        {
            var count = _inFlight.Count;
            if (Observer is { } observer)
            {
                foreach (var sequence in _inFlight.Keys)
                {
                    observer.OnCancelled(sequence);
                }
            }

            _inFlight.Clear();
            _cancelled += count;
            FinalizeReadyResults();
            return count;
        }
    }

    public StatisticsSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            var now = _clock.Elapsed;
            var cutoff = now - _options.RollingWindow;

            var rolling = new LatencyAccumulator();

            // Newest to oldest. Consecutive pairs are the same pairs in either direction,
            // and |a - b| is symmetric, so jitter is unaffected by the iteration order.
            for (var i = _samples.Count - 1; i >= 0; i--)
            {
                var sample = _samples[i];
                if (sample.SentAt < cutoff)
                {
                    break;
                }

                rolling.Add(sample);
            }

            // A sample inside the window was evicted from the bounded buffer:
            // the rolling figures cover less than the full window.
            var truncated = _lastEvictedSentAt is { } evicted && evicted >= cutoff;

            return new StatisticsSnapshot
            {
                Context = Context,
                StartedAt = StartedAt,
                TakenAt = now,
                Session = _session.ToStatistics(),
                Rolling = rolling.ToStatistics(),
                RollingWindow = _options.RollingWindow,
                RollingWindowTruncated = truncated,
                Sent = _sent,
                Pending = _inFlight.Count,
                AwaitingOrdering = _awaiting.Count,
                Cancelled = _cancelled,
                Skipped = _skipped,
                Rejected = _rejected,
                Latest = _latest,
                ConsecutiveFailures = _consecutiveFailures,
                ConsecutiveNoResponse = _consecutiveNoResponse,
                ConsecutiveLocalErrors = _consecutiveLocalErrors,
                ContainsSimulatedSamples = _containsSimulated,
            };
        }
    }

    /// <summary>Copies finalized samples sent at or after <paramref name="since"/>, oldest first.</summary>
    public IReadOnlyList<FinalizedSample> GetSamplesSince(TimeSpan since)
    {
        lock (_gate)
        {
            var first = _samples.Count;
            while (first > 0 && _samples[first - 1].SentAt >= since)
            {
                first--;
            }

            var result = new FinalizedSample[_samples.Count - first];
            for (var i = 0; i < result.Length; i++)
            {
                result[i] = _samples[first + i];
            }

            return result;
        }
    }

    /// <summary>Copies finalized samples with a sequence number above <paramref name="afterSequence"/>, oldest first.</summary>
    public IReadOnlyList<FinalizedSample> GetSamplesAfter(long afterSequence)
    {
        lock (_gate)
        {
            var first = _samples.Count;
            while (first > 0 && _samples[first - 1].SequenceNumber > afterSequence)
            {
                first--;
            }

            var result = new FinalizedSample[_samples.Count - first];
            for (var i = 0; i < result.Length; i++)
            {
                result[i] = _samples[first + i];
            }

            return result;
        }
    }

    /// <summary>Applies buffered results whose predecessors have all completed. Caller holds the lock.</summary>
    private void FinalizeReadyResults()
    {
        while (_awaiting.Count > 0)
        {
            var next = FirstKey(_awaiting);
            if (_inFlight.Count > 0 && FirstKey(_inFlight) < next)
            {
                // An earlier request is still in flight: wait for it.
                return;
            }

            var result = _awaiting[next];
            _awaiting.Remove(next);
            Apply(result);
        }
    }

    private void Apply(ProbeResult result)
    {
        var sample = FinalizedSample.From(result);
        _session.Add(sample);

        if (_samples.IsFull)
        {
            _lastEvictedSentAt = _samples.Oldest.SentAt;
        }

        _samples.Add(sample);

        Observer?.OnFinalized(sample, result);
        _consecutiveFailures = result.Outcome.IsSuccess() ? 0 : _consecutiveFailures + 1;
        _consecutiveNoResponse = result.Outcome.IsTargetResponse() ? 0 : _consecutiveNoResponse + 1;
        _consecutiveLocalErrors = result.Outcome == ProbeOutcome.LocalError ? _consecutiveLocalErrors + 1 : 0;
    }

    private static long FirstKey<TValue>(SortedDictionary<long, TValue> dictionary)
    {
        foreach (var key in dictionary.Keys)
        {
            return key;
        }

        throw new InvalidOperationException("The collection is empty.");
    }
}
