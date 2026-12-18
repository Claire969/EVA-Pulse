using System.Globalization;

namespace EvaPulse.Presentation.Chart;

// 6.5-m3 — timeline of the Pulsator chart: the metric shown (latency, jitter, loss) derived from the measured points
// themselves, the viewing range (presets, Live / Freeze, previous / next, zoom), and event markers. Pure; the view only
// draws what these produce. Nothing here sends anything or changes monitoring.

/// <summary>What the chart plots.</summary>
public enum ChartMetric
{
    /// <summary>Measured round-trip time of each answered attempt (ms).</summary>
    Latency,

    /// <summary>|RTT(n) − RTT(n−1)| of two consecutive answered attempts of one context, without a failure or gap between (ms).</summary>
    Jitter,

    /// <summary>Failed measured attempts / measured attempts over the preceding <see cref="ChartMetrics.LossWindow"/> of one context (%).</summary>
    Loss,
}

/// <summary>Derives the jitter and loss series from the measured points (never from today's aggregate).</summary>
public static class ChartMetrics
{
    /// <summary>Rolling window of the loss series (each point: the attempts sent in the 10 s before it, same context).</summary>
    public static readonly TimeSpan LossWindow = TimeSpan.FromSeconds(10);

    public static string Unit(ChartMetric metric) => metric == ChartMetric.Loss ? "%" : "ms";

    public static string Definition(ChartMetric metric) => metric switch
    {
        ChartMetric.Jitter => "Jitter (ms): |RTT(n) − RTT(n−1)| of consecutive answers of one context; no value across a failure, gap or context change.",
        ChartMetric.Loss => "Loss (%): failed measured attempts ÷ measured attempts in the preceding 10 s of one context; local errors, cancelled or skipped attempts are not counted.",
        _ => "Latency (ms): measured round-trip time of each answer; failures are marked, never drawn as 0 ms.",
    };

    /// <summary>
    /// The points of <paramref name="metric"/>, oldest first. Latency: the points themselves. Jitter: one point per
    /// answer that directly follows another answer of the same context within <paramref name="maximumGap"/>. Loss: one
    /// point per measured attempt (answer, error answer, no answer), with the failure share of its trailing window.
    /// Local errors are never measured attempts: they break the jitter chain and do not count in the loss.
    /// </summary>
    public static IReadOnlyList<ChartPoint> Derive(IReadOnlyList<ChartPoint> points, ChartMetric metric, TimeSpan maximumGap)
    {
        ArgumentNullException.ThrowIfNull(points);
        return metric switch
        {
            ChartMetric.Jitter => Jitter(points, maximumGap),
            ChartMetric.Loss => Loss(points),
            _ => points,
        };
    }

    private static List<ChartPoint> Jitter(IReadOnlyList<ChartPoint> points, TimeSpan maximumGap)
    {
        var result = new List<ChartPoint>();
        ChartPoint? previous = null;
        foreach (var point in points)
        {
            if (point.Kind == ChartPointKind.Success && point.RttMs is { } rtt)
            {
                if (previous is { } p && p.ContextId == point.ContextId && point.Time - p.Time <= maximumGap)
                {
                    result.Add(new ChartPoint(point.Time, Math.Abs(rtt - p.RttMs!.Value), ChartPointKind.Success, point.ContextId));
                }

                previous = point;
            }
            else
            {
                previous = null; // a failure or a local error breaks the chain: no jitter across it
            }
        }

        return result;
    }

    private static List<ChartPoint> Loss(IReadOnlyList<ChartPoint> points)
    {
        var result = new List<ChartPoint>();
        var measured = points.Where(p => p.Kind != ChartPointKind.LocalError).ToArray();
        var first = 0;
        var failures = 0;
        for (var i = 0; i < measured.Length; i++)
        {
            var point = measured[i];
            if (i > 0 && measured[i - 1].ContextId != point.ContextId)
            {
                first = i; // a new context starts a new window
                failures = 0;
            }

            if (point.Kind != ChartPointKind.Success)
            {
                failures++;
            }

            while (first < i && point.Time - measured[first].Time > LossWindow)
            {
                if (measured[first].Kind != ChartPointKind.Success)
                {
                    failures--;
                }

                first++;
            }

            var attempts = i - first + 1;
            result.Add(new ChartPoint(point.Time, 100.0 * failures / attempts, ChartPointKind.Success, point.ContextId));
        }

        return result;
    }
}

/// <summary>Kind of a timeline event (only from real observations).</summary>
public enum ChartEventKind
{
    /// <summary>The interface context changed while monitoring (address, gateway, adapter): amber.</summary>
    ContextChange,

    /// <summary>Monitoring paused / resumed / started / stopped by the user: gray, never a failure.</summary>
    UserAction,

    /// <summary>The computer slept / resumed (real power signal): gray.</summary>
    Sleep,

    /// <summary>A probe's first measured failure after an answer: red.</summary>
    Failure,

    /// <summary>A probe's first answer after a measured failure: green.</summary>
    Recovery,

    /// <summary>m3.1: the interface's operational status went down (Windows), wired or Wi-Fi.</summary>
    LinkDown,

    /// <summary>m3.1: the interface's operational status came back up.</summary>
    LinkUp,

    /// <summary>m3.1: the adapter is no longer listed by Windows (removed, disabled or driver reset — not distinguished).</summary>
    AdapterGone,

    /// <summary>m3.1: the adapter is listed again (same identity).</summary>
    AdapterBack,

    /// <summary>m3.1: Wi-Fi no longer associated (reason not exposed here).</summary>
    WifiDisconnected,

    /// <summary>m3.1: Wi-Fi associated (SSID / BSSID as reported).</summary>
    WifiConnected,

    /// <summary>m3.1: verified access point change (BSSID) on the same SSID, or SSID / channel change while connected.</summary>
    WifiChange,

    /// <summary>m3.1: IPv4 configuration change observed (address, prefix, gateway, DNS, DHCP / static, lease metadata).</summary>
    ConfigChange,

    /// <summary>m3.1: a probe could not run (no target, route through another interface): not a loss.</summary>
    ProbeUnavailable,
}

/// <summary>An event on the timeline (m3.1: with its evidence).</summary>
/// <param name="Time">Monotonic time (observation / detection time).</param>
/// <param name="Kind">Kind.</param>
/// <param name="Text">Short text (tooltip / accessible description).</param>
/// <param name="Probe">Affected probe label (Gateway / Upstream / Internet), when one.</param>
/// <param name="Detail">Observed before → after values, failure counts…</param>
/// <param name="Evidence">Where it comes from ("measured ICMP", "Windows interface status, 2 s read"…).</param>
/// <param name="Interface">Interface name at the time.</param>
/// <param name="Protocol">For probe events: "ICMP" or "DNS" (a DNS failure is a genuine DNS transaction).</param>
/// <param name="Count">For a recovery: measured failures in a row before it.</param>
public readonly record struct ChartEvent(TimeSpan Time, ChartEventKind Kind, string Text, string? Probe = null, string? Detail = null,
    string? Evidence = null, string? Interface = null, string? Protocol = null, int Count = 0)
{
    /// <summary>Problem side of an incident (opens it).</summary>
    public bool IsProblem => Kind is ChartEventKind.Failure or ChartEventKind.LinkDown or ChartEventKind.AdapterGone or ChartEventKind.WifiDisconnected;

    /// <summary>Neutral: user actions and sleep — never an incident, never loss.</summary>
    public bool IsNeutral => Kind is ChartEventKind.UserAction or ChartEventKind.Sleep or ChartEventKind.ProbeUnavailable;

    public string Describe() => string.Join(" · ", new[] { Text, Detail, Evidence }.Where(x => !string.IsNullOrEmpty(x)));
}

/// <summary>Bounded event log of one Pulsator (oldest dropped first).</summary>
public sealed class ChartEventLog
{
    public const int Capacity = 256;
    private readonly Queue<ChartEvent> _events = new();
    private readonly int _capacity;

    /// <summary>Live: the last <see cref="Capacity"/> events. m5 review: a recorded session's events (bounded by its size).</summary>
    public ChartEventLog(int capacity = Capacity) => _capacity = Math.Max(1, capacity);

    public long Version { get; private set; }

    public int Count => _events.Count;

    public void Add(ChartEvent item)
    {
        _events.Enqueue(item);
        while (_events.Count > _capacity)
        {
            _events.Dequeue();
        }

        Version++;
    }

    public IReadOnlyList<ChartEvent> Between(TimeSpan start, TimeSpan end) => _events.Where(e => e.Time >= start && e.Time <= end).ToArray();

    public IReadOnlyList<ChartEvent> All() => _events.ToArray();
}

/// <summary>
/// The displayed time range. Live follows the newest data; Freeze holds the displayed range (monitoring and history go
/// on — not a Pause); previous / next move by half a period; zoom steps through the presets. The range never claims
/// more than the RAM history keeps (<see cref="Retention"/>): older parts are reported as not retained.
/// </summary>
public sealed class ChartViewport
{
    public static IReadOnlyList<TimeSpan> Presets { get; } = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromHours(1)];

    /// <summary>The RAM history kept per probe (15 min).</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromMinutes(15);

    private TimeSpan? _frozenEnd;

    public TimeSpan Period { get; private set; } = Presets[0];

    public bool IsLive => _frozenEnd is null;

    public long Version { get; private set; }

    public (TimeSpan Start, TimeSpan End) Range(TimeSpan now)
    {
        var end = _frozenEnd is { } frozen ? Min(frozen, now) : now;
        return (end - Period, end);
    }

    /// <summary>The part of the range that can hold data: not before the RAM retention, not before monitoring time 0.</summary>
    public (TimeSpan Start, TimeSpan End) Retained(TimeSpan now)
    {
        var (start, end) = Range(now);
        var oldest = Max(TimeSpan.Zero, now - Retention);
        return (Max(start, oldest), end);
    }

    /// <summary>
    /// m3.1: short truthful available-range text: what this range can show, and why it is less (monitoring started
    /// later, or older than the 15 min kept). Null when the whole range can hold data.
    /// </summary>
    public string? AvailableRange(TimeSpan now, TimeSpan? firstData)
    {
        var (start, end) = Range(now);
        var oldest = Max(TimeSpan.Zero, now - Retention);
        if (firstData is { } first && first > start && first >= oldest) // first sample ever kept is still kept: a late start
        {
            return first >= end ? "No data in this range yet." : $"Data from {ViewLabel(end - first)} only: monitoring started later.";
        }

        return RetentionNote(now);
    }

    /// <summary>A note when part of the range is older than what is kept (honest about the 1 h view).</summary>
    public string? RetentionNote(TimeSpan now)
    {
        var (start, _) = Range(now);
        var (retainedStart, end) = Retained(now);
        if (retainedStart <= start)
        {
            return null;
        }

        return retainedStart >= end
            ? "This range is older than the 15 min kept in memory: no data."
            : string.Create(CultureInfo.InvariantCulture, $"Only the last {ViewLabel(end - retainedStart)} of this range are kept in memory (15 min maximum).");
    }

    public void SetPeriod(TimeSpan period)
    {
        if (period > TimeSpan.Zero && period != Period)
        {
            Period = period;
            Version++;
        }
    }

    public void Freeze(TimeSpan now)
    {
        if (_frozenEnd is null)
        {
            _frozenEnd = now;
            Version++;
        }
    }

    public void Live()
    {
        if (_frozenEnd is not null)
        {
            _frozenEnd = null;
            Version++;
        }
    }

    /// <summary>Half a period back (freezes). Not before the retained history.</summary>
    public void Previous(TimeSpan now)
    {
        var (_, end) = Range(now);
        var floor = Max(TimeSpan.Zero, now - Retention) + Period;
        _frozenEnd = Max(Min(floor, now), end - (Period / 2));
        Version++;
    }

    /// <summary>Half a period forward; reaching now returns to Live.</summary>
    public void Next(TimeSpan now)
    {
        if (_frozenEnd is not { } end)
        {
            return;
        }

        var next = end + (Period / 2);
        _frozenEnd = next >= now ? null : next;
        Version++;
    }

    public void ZoomIn() => Step(-1);

    public void ZoomOut() => Step(+1);

    private void Step(int direction)
    {
        var index = Presets.ToList().FindIndex(p => p >= Period);
        index = Math.Clamp((index < 0 ? Presets.Count - 1 : index) + direction, 0, Presets.Count - 1);
        SetPeriod(Presets[index]);
    }

    public static string ViewLabel(TimeSpan span) => span.TotalMinutes >= 60
        ? string.Create(CultureInfo.InvariantCulture, $"{span.TotalHours:0.#} h")
        : span.TotalSeconds >= 60
            ? string.Create(CultureInfo.InvariantCulture, $"{span.TotalMinutes:0.#} min")
            : string.Create(CultureInfo.InvariantCulture, $"{span.TotalSeconds:0} s");

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
