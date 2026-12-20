using EvaPulse.Core.Models;

namespace EvaPulse.Core.Recording;

// 6.5-m5.1 — long sessions. A historical review never loads a whole session into memory: it asks the archive for one
// time window at a time. A window small enough is returned as raw measurements; a wider one as a bounded reduction
// (time buckets) that keeps the real minima / maxima, every measured failure (counted), local errors, context changes
// and data holes. Statistics are always computed over every stored measurement of the window, never over the reduction.

/// <summary>A closed UTC time range [From, To].</summary>
public sealed record RecordingRange(DateTimeOffset FromUtc, DateTimeOffset ToUtc)
{
    public TimeSpan Length => ToUtc - FromUtc;

    public bool Contains(DateTimeOffset utc) => utc >= FromUtc && utc <= ToUtc;

    /// <summary>A span [start, end] meets the range; an open span (no end) reaches the end of the session.</summary>
    public bool Intersects(DateTimeOffset start, DateTimeOffset? end) => start <= ToUtc && (end ?? DateTimeOffset.MaxValue) >= FromUtc;
}

/// <summary>Stored item counts of a session (one read snapshot).</summary>
public sealed record RecordedCounts(long Measurements, long Events, long Outages, long Gaps);

/// <summary>
/// What a review needs before any measurement is read: the session, its true first and last recorded times, its counts,
/// and its outage rows and writer gaps (bounded; independent of any sample reduction).
/// </summary>
public sealed record RecordingOverview(RecordingSessionInfo Session, DateTimeOffset FirstUtc, DateTimeOffset LastUtc, RecordedCounts Counts,
    IReadOnlyList<RecordedOutage> Outages, IReadOnlyList<RecordingGap> Gaps, DateTimeOffset SnapshotUtc)
{
    public RecordingRange Whole => new(FirstUtc, LastUtc);

    public bool OutagesTruncated => Outages.Count < Counts.Outages;

    public bool GapsTruncated => Gaps.Count < Counts.Gaps;

    /// <summary>False for a database not yet upgraded by the recorder (no time index): ranges are read by a session scan (slower, same results).</summary>
    public bool IndexedRanges { get; init; } = true;
}

/// <summary>What one point of a reduced window stands for.</summary>
public enum ReducedPointKind
{
    /// <summary>Real round-trip time (the lowest or highest of its bucket segment), at its real send time.</summary>
    Latency,

    /// <summary>Real jitter value |RTT(n) − RTT(n−1)| (lowest or highest of the segment).</summary>
    Jitter,

    /// <summary>Real trailing-10 s loss share of one attempt (lowest or highest of the segment), in %.</summary>
    Loss,

    /// <summary>Measured failed attempts (no answer); <see cref="RecordedReducedPoint.Count"/> of them, at the first one's time.</summary>
    Failure,

    /// <summary>Attempts the computer could not send (never loss).</summary>
    LocalError,

    /// <summary>Error answers (with a round-trip time), counted; the first one's value.</summary>
    ResponseError,
}

/// <summary>One point of a reduced window. <see cref="BreakBefore"/>: missing data, an outage or a context change precedes it (no line across).</summary>
public readonly record struct RecordedReducedPoint(string Probe, Guid ContextId, DateTimeOffset AtUtc, ReducedPointKind Kind, double? Value, int Count, bool BreakBefore);

/// <summary>
/// Exact per-probe figures over every stored measurement of a range. <i>Sent</i> = measured attempts + local errors
/// (cancelled excluded); <i>answered</i> = success with a round-trip time; <i>failed</i> = measured, not a success;
/// <i>loss</i> = failed ÷ (answered + failed); latency min / mean / 95th percentile (nearest rank) / max of the answers;
/// <i>jitter</i> = mean |Δ| between consecutive answers of one context, in send order.
/// </summary>
public sealed record RecordedProbeStats(string Probe, IReadOnlyList<string> Targets, long Sent, long Answered, long Failed, long LocalErrors,
    double? MinMs, double? AvgMs, double? P95Ms, double? MaxMs, double? JitterMs)
{
    public double? LossPercent => Answered + Failed > 0 ? 100.0 * Failed / (Answered + Failed) : null;
}

/// <summary>A request for one window of a session.</summary>
/// <param name="Range">UTC range.</param>
/// <param name="Buckets">Time buckets of a reduced window (about the chart's pixel width or more).</param>
/// <param name="RawLimit">Up to this many measurements, the window is returned raw.</param>
/// <param name="MaxEvents">Events returned for the window (the total is always given).</param>
public sealed record RecordingWindowRequest(RecordingRange Range, int Buckets = 1600, int RawLimit = 60_000, int MaxEvents = 20_000);

/// <summary>One window of a session: raw measurements or a reduction, the window's events (bounded) and exact statistics.</summary>
public sealed record RecordedWindow(RecordingRange Range, long Measurements, IReadOnlyList<RecordedMeasurement>? Raw, IReadOnlyList<RecordedReducedPoint> Reduced,
    TimeSpan BucketWidth, IReadOnlyList<RecordedEvent> Events, long EventsInRange, IReadOnlyList<RecordedProbeStats> Stats)
{
    public bool IsRaw => Raw is not null;

    public bool EventsTruncated => Events.Count < EventsInRange;
}

/// <summary>
/// Receives a session read in one snapshot, in this order: <see cref="Begin"/>, every measurement (send order), every
/// event, every outage row, every gap, <see cref="End"/>. With a range: measurements and events inside it, outage rows
/// and gaps that meet it (whole rows as stored, never clipped or merged).
/// </summary>
public interface IRecordedSessionVisitor
{
    void Begin(RecordingSessionInfo session, RecordedCounts counts, RecordingRange? range);

    void Measurement(RecordedMeasurement measurement);

    void Event(RecordedEvent recordedEvent);

    void Outage(RecordedOutage outage);

    void Gap(RecordingGap gap);

    void End();
}

/// <summary>
/// Builds a <see cref="RecordedWindow"/> from a session's measurements streamed in send order (pure; bounded memory:
/// at most <see cref="RecordingWindowRequest.RawLimit"/> raw rows, a few points per bucket and probe, and 10 s of
/// attempts per probe for the trailing loss). The exact 95th percentile needs every answer's round-trip time: they are
/// kept (8 bytes each) while the window is built, up to <see cref="MaxExactPercentileSamples"/> per probe — beyond that
/// the percentile is reported as unavailable, never estimated.
/// </summary>
public sealed class RecordingWindowBuilder
{
    /// <summary>Answers per probe kept for the exact 95th percentile (4 M ≈ 32 MB; 72 h of a 200 ms probe is 1.3 M).</summary>
    public const int MaxExactPercentileSamples = 4_000_000;

    private static readonly TimeSpan LossWindow = TimeSpan.FromSeconds(10);
    private readonly RecordingWindowRequest _request;
    private readonly long _rangeTicks;
    private readonly int _buckets;
    private readonly Dictionary<string, ProbeState> _probes = new(StringComparer.Ordinal);
    private readonly List<RecordedReducedPoint> _reduced = [];
    private List<RecordedMeasurement>? _raw = [];
    private long _count;

    public RecordingWindowBuilder(RecordingWindowRequest request)
    {
        _request = request ?? throw new ArgumentNullException(nameof(request));
        _rangeTicks = Math.Max(1, request.Range.Length.Ticks);
        _buckets = Math.Clamp(request.Buckets, 1, 100_000);
    }

    public long Count => _count;

    /// <summary>The caller knows the window is too large to be raw (it may then stream only the columns a reduction needs).</summary>
    public bool ForceReduced
    {
        get => _raw is null;
        init
        {
            if (value)
            {
                _raw = null;
            }
        }
    }

    public TimeSpan BucketWidth => TimeSpan.FromTicks(Math.Max(1, _rangeTicks / _buckets));

    /// <summary>Adds the next measurement (send order). Measurements outside the range are ignored.</summary>
    public void Add(RecordedMeasurement m)
    {
        ArgumentNullException.ThrowIfNull(m);
        if (!_request.Range.Contains(m.SentUtc))
        {
            return;
        }

        _count++;
        if (_raw is not null)
        {
            if (_raw.Count < _request.RawLimit)
            {
                _raw.Add(m);
            }
            else
            {
                _raw = null; // too many for a raw window: the reduction (always built) is returned
            }
        }

        if (!_probes.TryGetValue(m.Probe, out var probe))
        {
            probe = new ProbeState(m.Probe);
            _probes.Add(m.Probe, probe);
        }

        var outcome = Outcome(m.Outcome);
        if (outcome == ProbeOutcome.Cancelled)
        {
            return; // never an attempt, never drawn
        }

        probe.Stats(m, outcome);
        probe.Reduce(this, m, outcome);
    }

    /// <summary>The window, with the range's events (bounded by the caller) and their total.</summary>
    public RecordedWindow Build(IReadOnlyList<RecordedEvent> events, long eventsInRange)
    {
        ArgumentNullException.ThrowIfNull(events);
        foreach (var probe in _probes.Values)
        {
            probe.Flush(this);
        }

        var stats = Order(_probes.Keys).Select(p => _probes[p].Result()).ToArray();
        var reduced = _raw is null ? _reduced.OrderBy(p => p.AtUtc).ThenBy(p => p.Probe, StringComparer.Ordinal).ToArray() : [];
        return new RecordedWindow(_request.Range, _count, _raw?.ToArray(), reduced, BucketWidth, events, eventsInRange, stats);
    }

    /// <summary>Gateway, Upstream, Internet first, then any other probe by name.</summary>
    public static IEnumerable<string> Order(IEnumerable<string> probes)
    {
        string[] known = ["Gateway", "Upstream", "Internet"];
        var all = probes.ToArray();
        return known.Where(all.Contains).Concat(all.Except(known).Order(StringComparer.Ordinal));
    }

    /// <summary>Nearest-rank index of the 95th percentile among <paramref name="answered"/> sorted values.</summary>
    public static long Percentile95Index(long answered) => answered <= 0 ? -1 : Math.Clamp((long)Math.Ceiling(0.95 * answered) - 1, 0, answered - 1);

    public static ProbeOutcome Outcome(string outcome) =>
        Enum.TryParse<ProbeOutcome>(outcome, out var parsed) && Enum.IsDefined(parsed) && !outcome.All(char.IsAsciiDigit) ? parsed : ProbeOutcome.LocalError;

    private int Bucket(DateTimeOffset at) => (int)Math.Clamp((at - _request.Range.FromUtc).Ticks * _buckets / _rangeTicks, 0, _buckets - 1);

    private void Emit(RecordedReducedPoint point) => _reduced.Add(point);

    /// <summary>Per probe: exact statistics, the current bucket segment, the jitter chain and the trailing loss window.</summary>
    private sealed class ProbeState(string name)
    {
        private readonly HashSet<string> _targets = new(StringComparer.Ordinal);
        private readonly Queue<(DateTimeOffset At, bool Failed)> _lossWindow = new();
        private List<double>? _rtts = [];
        private long _sent;
        private long _answered;
        private long _failed;
        private long _local;
        private double _min = double.MaxValue;
        private double _max = double.MinValue;
        private double _sum;
        private double _jitterSum;
        private long _jitterCount;
        private (Guid Context, double Rtt)? _lastAnswer;    // statistics: consecutive answers of one context
        private (Guid Context, double Rtt)? _chain; // chart jitter: broken by a failure or a hole
        private Guid? _lossContext;
        private int _lossFailures;
        private DateTimeOffset? _lastAt;
        private Guid? _lastContext;
        private long _minDeltaTicks = long.MaxValue;
        private bool _breakPending;
        private Segment? _segment;

        public void Stats(RecordedMeasurement m, ProbeOutcome outcome)
        {
            if (_targets.Count < 16)
            {
                _targets.Add(m.Target);
            }

            _sent++;
            if (outcome == ProbeOutcome.LocalError)
            {
                _local++;
                return;
            }

            if (outcome != ProbeOutcome.Success)
            {
                _failed++;
                return;
            }

            if (m.RoundTripMs is not { } rtt)
            {
                return; // an answer without a time: measured, neither answered nor failed (same rule as before)
            }

            _answered++;
            if (_rtts is not null)
            {
                if (_rtts.Count < MaxExactPercentileSamples)
                {
                    _rtts.Add(rtt);
                }
                else
                {
                    _rtts = null; // too many to keep: the percentile is reported as unavailable
                }
            }

            _sum += rtt;
            _min = Math.Min(_min, rtt);
            _max = Math.Max(_max, rtt);
            if (_lastAnswer is { } last && last.Context == m.ContextId)
            {
                _jitterSum += Math.Abs(rtt - last.Rtt);
                _jitterCount++;
            }

            _lastAnswer = (m.ContextId, rtt);
        }

        public void Reduce(RecordingWindowBuilder owner, RecordedMeasurement m, ProbeOutcome outcome)
        {
            // Data hole: longer than 2.5 × the probe's observed cadence (+50 ms), like the live chart's gap rule.
            var hole = false;
            if (_lastAt is { } previous)
            {
                var delta = (m.SentUtc - previous).Ticks;
                if (delta > 0)
                {
                    hole = _minDeltaTicks != long.MaxValue && delta > (_minDeltaTicks * 5 / 2) + TimeSpan.TicksPerMillisecond * 50;
                    _minDeltaTicks = Math.Min(_minDeltaTicks, delta);
                }
            }

            var contextChange = _lastContext is { } context && context != m.ContextId;
            if (contextChange)
            {
                _minDeltaTicks = long.MaxValue; // a new context may have another cadence
            }

            _lastAt = m.SentUtc;
            _lastContext = m.ContextId;
            var bucket = owner.Bucket(m.SentUtc);
            if (hole || contextChange || _segment is null || _segment.Bucket != bucket)
            {
                Flush(owner);
                _breakPending |= hole || contextChange;
                _segment = new Segment(bucket, m.ContextId, _breakPending);
                _breakPending = false;
            }

            if (hole || contextChange)
            {
                _chain = null;
            }

            // Trailing 10 s loss share of each measured attempt (one context), as the live chart computes it.
            if (outcome != ProbeOutcome.LocalError)
            {
                if (_lossContext != m.ContextId)
                {
                    _lossWindow.Clear();
                    _lossFailures = 0;
                    _lossContext = m.ContextId;
                }

                var failedAttempt = outcome != ProbeOutcome.Success;
                _lossWindow.Enqueue((m.SentUtc, failedAttempt));
                _lossFailures += failedAttempt ? 1 : 0;
                while (_lossWindow.Count > 1 && m.SentUtc - _lossWindow.Peek().At > LossWindow)
                {
                    _lossFailures -= _lossWindow.Dequeue().Failed ? 1 : 0;
                }

                _segment.Track(ReducedPointKind.Loss, 100.0 * _lossFailures / _lossWindow.Count, m.SentUtc);
            }

            switch (outcome)
            {
                case ProbeOutcome.Success when m.RoundTripMs is { } rtt:
                    _segment.Track(ReducedPointKind.Latency, rtt, m.SentUtc);
                    if (_chain is { } chain && chain.Context == m.ContextId)
                    {
                        _segment.Track(ReducedPointKind.Jitter, Math.Abs(rtt - chain.Rtt), m.SentUtc);
                    }

                    _chain = (m.ContextId, rtt);
                    break;
                case ProbeOutcome.Success:
                    _segment.Count(ReducedPointKind.LocalError, m.SentUtc, null); // an answer without a time is never drawn as 0 ms
                    _chain = null;
                    break;
                case ProbeOutcome.LocalError:
                    _segment.Count(ReducedPointKind.LocalError, m.SentUtc, null);
                    _chain = null;
                    break;
                default:
                    if (m.RoundTripMs is { } errorRtt)
                    {
                        _segment.Count(ReducedPointKind.ResponseError, m.SentUtc, errorRtt);
                    }
                    else
                    {
                        _segment.Count(ReducedPointKind.Failure, m.SentUtc, null);
                    }

                    _chain = null;
                    break;
            }
        }

        public void Flush(RecordingWindowBuilder owner)
        {
            _segment?.Emit(owner, name);
            _segment = null;
        }

        public RecordedProbeStats Result()
        {
            double? p95 = null;
            if (_rtts is { Count: > 0 } rtts)
            {
                rtts.Sort();
                p95 = rtts[(int)Percentile95Index(rtts.Count)];
                _rtts = null; // released
            }

            return Figures(p95);
        }

        private RecordedProbeStats Figures(double? p95) => new(
            name,
            _targets.Order(StringComparer.Ordinal).ToArray(),
            _sent,
            _answered,
            _failed,
            _local,
            _answered > 0 ? _min : null,
            _answered > 0 ? _sum / _answered : null,
            p95,
            _answered > 0 ? _max : null,
            _jitterCount > 0 ? _jitterSum / _jitterCount : null);
    }

    /// <summary>One bucket of one probe and context: the extremes of each value kind (at their real times) and counted marks.</summary>
    private sealed class Segment(int bucket, Guid context, bool breakBefore)
    {
        private readonly Dictionary<ReducedPointKind, (double Min, DateTimeOffset MinAt, double Max, DateTimeOffset MaxAt)> _values = [];
        private readonly Dictionary<ReducedPointKind, (int Count, DateTimeOffset First, double? Value)> _marks = [];

        public int Bucket { get; } = bucket;

        public void Track(ReducedPointKind kind, double value, DateTimeOffset at)
        {
            if (!_values.TryGetValue(kind, out var v))
            {
                _values[kind] = (value, at, value, at);
                return;
            }

            _values[kind] = (value < v.Min ? value : v.Min, value < v.Min ? at : v.MinAt, value > v.Max ? value : v.Max, value > v.Max ? at : v.MaxAt);
        }

        public void Count(ReducedPointKind kind, DateTimeOffset at, double? value)
        {
            _marks[kind] = _marks.TryGetValue(kind, out var m) ? (m.Count + 1, m.First, m.Value) : (1, at, value);
        }

        public void Emit(RecordingWindowBuilder owner, string probe)
        {
            var points = new List<RecordedReducedPoint>();
            foreach (var (kind, v) in _values)
            {
                points.Add(new RecordedReducedPoint(probe, context, v.MinAt, kind, v.Min, 1, false));
                if (v.MaxAt != v.MinAt || v.Max != v.Min)
                {
                    points.Add(new RecordedReducedPoint(probe, context, v.MaxAt, kind, v.Max, 1, false));
                }
            }

            foreach (var (kind, m) in _marks)
            {
                points.Add(new RecordedReducedPoint(probe, context, m.First, kind, m.Value, m.Count, false));
            }

            points.Sort((a, b) => a.AtUtc.CompareTo(b.AtUtc));
            for (var i = 0; i < points.Count; i++)
            {
                // the break applies to the first point of every value kind of this segment
                var first = breakBefore && points.FindIndex(p => p.Kind == points[i].Kind) == i;
                owner.Emit(points[i] with { BreakBefore = first });
            }
        }
    }
}
