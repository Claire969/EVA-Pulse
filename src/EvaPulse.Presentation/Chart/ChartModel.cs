using System.Globalization;
using EvaPulse.Core.Collections;
using EvaPulse.Core.Models;
using EvaPulse.Core.Statistics;

namespace EvaPulse.Presentation.Chart;

/// <summary>What happened at one point of the chart.</summary>
public enum ChartPointKind
{
    /// <summary>Successful answer: plotted at its response time.</summary>
    Success,

    /// <summary>The target answered with an error (DNS SERVFAIL, NXDOMAIN…): plotted, and marked.</summary>
    ResponseError,

    /// <summary>No answer (timeout, unreachable): never plotted as a latency; red marker, line broken.</summary>
    Loss,

    /// <summary>Could not be sent from this computer: amber marker, line broken, never shown as loss.</summary>
    LocalError,
}

/// <summary>One sample on the chart.</summary>
/// <param name="Time">Monotonic send time.</param>
/// <param name="RttMs">Response time; null when the target did not answer.</param>
/// <param name="Kind">What happened.</param>
/// <param name="ContextId">Measurement context: lines are never drawn across contexts.</param>
/// <param name="Weight">m5.1: attempts this point stands for (a reduced historical window counts its failures; live points are 1).</param>
/// <param name="BreakBefore">m5.1: missing data precedes this point (a reduced window marks holes explicitly): no line across.</param>
public readonly record struct ChartPoint(TimeSpan Time, double? RttMs, ChartPointKind Kind, Guid ContextId, int Weight = 1, bool BreakBefore = false)
{
    public static ChartPoint? From(FinalizedSample sample, Guid contextId) => sample.Outcome switch
    {
        ProbeOutcome.Cancelled => null,
        ProbeOutcome.Success => new ChartPoint(sample.SentAt, sample.RoundTripTime!.Value.TotalMilliseconds, ChartPointKind.Success, contextId),
        ProbeOutcome.LocalError => new ChartPoint(sample.SentAt, null, ChartPointKind.LocalError, contextId),
        _ when sample.RoundTripTime is { } rtt => new ChartPoint(sample.SentAt, rtt.TotalMilliseconds, ChartPointKind.ResponseError, contextId),
        _ => new ChartPoint(sample.SentAt, null, ChartPointKind.Loss, contextId),
    };
}

/// <summary>Bounded chart history of one probe, fed incrementally from the engine.</summary>
public sealed class ChartSeries
{
    private readonly RingBuffer<ChartPoint> _points;
    private Guid? _context;
    private long _lastSequence;

    public ChartSeries(int capacity = 9_200) => _points = new RingBuffer<ChartPoint>(capacity);

    /// <summary>Context and last sequence already received (pass them back to the engine).</summary>
    public Guid? ContextId => _context;

    public long LastSequence => _lastSequence;

    public int Count => _points.Count;

    /// <summary>m3.1: send time of the oldest point kept (null when empty).</summary>
    public TimeSpan? FirstTime => _points.Count > 0 ? _points[0].Time : null;

    /// <summary>Increases whenever points are added; the chart redraws only when it changes.</summary>
    public long Version { get; private set; }

    /// <summary>
    /// m5.1: the points already hold the values of the chart's selected metric (a reduced historical window gives real
    /// minima / maxima of latency, jitter or trailing loss per bucket): the chart draws them as they are, without deriving.
    /// </summary>
    public bool PreDerived { get; private set; }

    /// <summary>m5.1: replaces the content with ready points, oldest first (historical review only).</summary>
    public void Replace(IReadOnlyList<ChartPoint> points, bool preDerived)
    {
        ArgumentNullException.ThrowIfNull(points);
        _points.Clear();
        foreach (var point in points)
        {
            _points.Add(point);
        }

        _context = points.Count > 0 ? points[^1].ContextId : null;
        _lastSequence = 0;
        PreDerived = preDerived;
        Version++;
    }

    /// <summary>Adds the samples of a batch. A new context id starts a new segment (no line across it).</summary>
    public void Append(Guid? contextId, IReadOnlyList<FinalizedSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (contextId is not { } context)
        {
            return;
        }

        if (_context != context)
        {
            _context = context;
            _lastSequence = 0;
        }

        foreach (var sample in samples)
        {
            if (sample.SequenceNumber <= _lastSequence)
            {
                continue;
            }

            _lastSequence = sample.SequenceNumber;
            if (ChartPoint.From(sample, context) is { } point)
            {
                _points.Add(point);
                Version++;
            }
        }
    }

    /// <summary>Points sent at or after <paramref name="since"/>, oldest first.</summary>
    public IReadOnlyList<ChartPoint> Since(TimeSpan since)
    {
        var first = _points.Count;
        while (first > 0 && _points[first - 1].Time >= since)
        {
            first--;
        }

        var result = new ChartPoint[_points.Count - first];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = _points[first + i];
        }

        return result;
    }

    public void Clear()
    {
        _points.Clear();
        _context = null;
        _lastSequence = 0;
        Version++;
    }
}

/// <summary>One pixel column of a series: the range of response times in that column.</summary>
/// <param name="X">Column index (0 = left edge).</param>
/// <param name="Minimum">Lowest response time in the column.</param>
/// <param name="Maximum">Highest response time in the column — spikes are always kept.</param>
/// <param name="Entry">First response time in the column (joins the previous column).</param>
/// <param name="Exit">Last response time in the column (joins the next column).</param>
/// <param name="ConnectToPrevious">
/// True only when the previous plotted column is close in time, in the same context, with no loss,
/// local error or gap in between. Otherwise the line is broken: nothing is interpolated.
/// </param>
public readonly record struct ChartColumn(int X, double Minimum, double Maximum, double Entry, double Exit, bool ConnectToPrevious);

/// <summary>A marker drawn at a column (loss, local error, error answer, context change).</summary>
public enum ChartMarkerKind
{
    Loss,
    LocalError,
    ResponseError,
    ContextStart,
}

/// <summary>A marker at a column.</summary>
/// <param name="X">Column index.</param>
/// <param name="Kind">What it marks.</param>
/// <param name="Count">m3.1: attempts of this kind aggregated in the column (one mark, with the count on hover).</param>
public readonly record struct ChartMarker(int X, ChartMarkerKind Kind, int Count = 1);

/// <summary>Decimated series, ready to draw.</summary>
/// <param name="Columns">Plotted columns, left to right.</param>
/// <param name="Markers">Markers, at most one per kind and column.</param>
/// <param name="MaximumMs">Highest response time present (for the scale).</param>
public sealed record DecimatedSeries(IReadOnlyList<ChartColumn> Columns, IReadOnlyList<ChartMarker> Markers, double MaximumMs);

/// <summary>
/// Min/max-per-pixel decimation. However many samples fall into one pixel column, its lowest and highest
/// response time are kept (a single spike stays visible) and any loss or local error in it is marked
/// (a single loss stays visible). Pure and deterministic.
/// </summary>
public static class ChartDecimator
{
    public static DecimatedSeries Decimate(IReadOnlyList<ChartPoint> points, TimeSpan start, TimeSpan end, int width, TimeSpan maximumGap)
    {
        ArgumentNullException.ThrowIfNull(points);
        var columns = new List<ChartColumn>();
        var markers = new Dictionary<(int X, ChartMarkerKind Kind), int>();
        void Mark(int at, ChartMarkerKind kind, int weight = 1) => markers[(at, kind)] = markers.GetValueOrDefault((at, kind)) + Math.Max(1, weight);
        if (width <= 0 || end <= start)
        {
            return new DecimatedSeries(columns, [], 0);
        }

        var span = (end - start).Ticks;
        double maximum = 0;

        // State of the column being built.
        var currentX = -1;
        double min = 0, max = 0, entry = 0, exit = 0;
        var connect = false;
        var hasRtt = false;

        // State of the previous plotted point.
        TimeSpan? lastRttTime = null;
        Guid? lastContext = null;
        var broken = true;

        void Flush()
        {
            if (hasRtt)
            {
                columns.Add(new ChartColumn(currentX, min, max, entry, exit, connect));
            }

            hasRtt = false;
        }

        foreach (var point in points)
        {
            if (point.Time < start || point.Time > end)
            {
                continue;
            }

            var x = (int)Math.Min(width - 1, (point.Time - start).Ticks * width / span);
            if (x != currentX)
            {
                Flush();
                currentX = x;
            }

            if (lastContext is { } previousContext && previousContext != point.ContextId)
            {
                Mark(x, ChartMarkerKind.ContextStart);
                broken = true;
            }

            lastContext = point.ContextId;
            if (point.BreakBefore)
            {
                broken = true;
            }

            switch (point.Kind)
            {
                case ChartPointKind.Loss:
                    Mark(x, ChartMarkerKind.Loss, point.Weight);
                    broken = true;
                    continue;
                case ChartPointKind.LocalError:
                    Mark(x, ChartMarkerKind.LocalError, point.Weight);
                    broken = true;
                    continue;
                case ChartPointKind.ResponseError:
                    Mark(x, ChartMarkerKind.ResponseError, point.Weight);
                    break;
            }

            var rtt = point.RttMs!.Value;
            maximum = Math.Max(maximum, rtt);
            var joins = !broken && lastRttTime is { } t && point.Time - t <= maximumGap;

            if (!hasRtt)
            {
                hasRtt = true;
                min = max = entry = exit = rtt;
                connect = joins;
            }
            else
            {
                if (!joins)
                {
                    // A break inside one column: start a new column at the same X so the line is not joined.
                    Flush();
                    hasRtt = true;
                    min = max = entry = exit = rtt;
                    connect = false;
                }
                else
                {
                    min = Math.Min(min, rtt);
                    max = Math.Max(max, rtt);
                    exit = rtt;
                }
            }

            lastRttTime = point.Time;
            broken = false;
        }

        Flush();
        return new DecimatedSeries(columns, markers.Select(m => new ChartMarker(m.Key.X, m.Key.Kind, m.Value)).OrderBy(m => m.X).ThenBy(m => m.Kind).ToArray(), maximum);
    }
}

/// <summary>Vertical scale with round numbers ("nice" maximum and ticks).</summary>
/// <param name="MaximumMs">Top of the chart.</param>
/// <param name="Ticks">Grid values, from 0 to the maximum.</param>
public sealed record ChartScale(double MaximumMs, IReadOnlyList<double> Ticks)
{
    /// <summary>Smallest nice maximum (1, 2, 5 × 10ⁿ ms, at least 5 ms) above the data with 10 % headroom.</summary>
    public static ChartScale For(double dataMaximumMs)
    {
        var target = Math.Max(5, dataMaximumMs * 1.1);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(target)));
        double nice;
        if (target <= magnitude)
        {
            nice = magnitude;
        }
        else if (target <= 2 * magnitude)
        {
            nice = 2 * magnitude;
        }
        else if (target <= 5 * magnitude)
        {
            nice = 5 * magnitude;
        }
        else
        {
            nice = 10 * magnitude;
        }

        var step = nice / 4;
        var ticks = Enumerable.Range(0, 5).Select(i => Math.Round(i * step, 6)).ToArray();
        return new ChartScale(nice, ticks);
    }

    public static string Label(double ms) => ms >= 1000
        ? (ms / 1000).ToString("0.#", CultureInfo.InvariantCulture) + " s"
        : ms.ToString("0.##", CultureInfo.InvariantCulture) + " ms";
}
