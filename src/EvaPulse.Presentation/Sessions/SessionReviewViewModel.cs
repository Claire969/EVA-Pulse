using System.Globalization;
using EvaPulse.Core.Models;
using EvaPulse.Core.Recording;
using EvaPulse.Core.Statistics;
using EvaPulse.Presentation.Chart;

namespace EvaPulse.Presentation.Sessions;

/// <summary>Per-probe figures over the reviewed window (definitions in <see cref="SessionReviewViewModel"/>).</summary>
public sealed record ProbeReviewStats(string Probe, string Target, int Sent, int Received, int Failed, int LocalErrors, double? LossPercent,
    double? MinMs, double? AvgMs, double? P95Ms, double? MaxMs, double? JitterMs)
{
    public string LossText => LossPercent is { } loss ? loss.ToString("0.0", CultureInfo.InvariantCulture) + " %" : "—";

    public string LatencyText => AvgMs is { } avg
        ? string.Create(CultureInfo.InvariantCulture, $"{MinMs:0.#} / {avg:0.#} / {P95Ms:0.#} / {MaxMs:0.#} ms")
        : "—";

    public string JitterText => JitterMs is { } j ? j.ToString("0.0", CultureInfo.InvariantCulture) + " ms" : "—";

    public string CountsText => string.Create(CultureInfo.InvariantCulture,
        $"{Sent} sent · {Received} answered · {Failed} failed{(LocalErrors > 0 ? $" · {LocalErrors} local errors (not loss)" : string.Empty)}");
}

/// <summary>
/// 6.5-m5 — offline review of one recorded session, with the Pulsator's timeline primitives (no monitoring engine, no
/// probe, no traffic). Time axis: offset from the session's first item (UTC kept; shown in local time).
/// <list type="bullet">
/// <item>Series are built from the stored measurements only: a line never crosses a context change; a failure is a
/// mark with no RTT; nothing is interpolated across a gap, a pause or an outage.</item>
/// <item><b>Definitions</b> (window or whole session): <i>sent</i> = measured attempts (cancelled attempts excluded);
/// <i>answered</i> = Success; <i>failed</i> = no answer or an error answer (Timeout, unreachable…); <i>local errors</i>
/// (the probe could not send) are not loss; <i>loss</i> = failed ÷ (answered + failed); <i>latency</i> = min / mean /
/// 95th percentile / max of real round-trip times; <i>jitter</i> = mean |Δ| between consecutive answered attempts of the
/// same context. Outage spans, pauses, writer gaps and missing data are never counted as failures.</item>
/// <item>Outage rows are shown as stored. A row still Open in a finalized session is flagged as a legacy m4 row (end not
/// recorded), one in an interrupted session as "end not observed", rows of one session within 2 ms of each other as a
/// possible legacy duplicate — never merged, deleted or given a recovery.</item>
/// </list>
/// </summary>
public sealed class SessionReviewViewModel : ObservableObject
{
    private static readonly string[] ProbeOrder = ["Gateway", "Upstream", "Internet"];
    private readonly RecordedSessionData _data;
    private readonly DateTimeOffset _origin;
    private readonly TimeSpan _duration;
    private readonly Dictionary<string, RecordedMeasurement[]> _byProbe;
    private TimeSpan _start;
    private TimeSpan _end;
    private ChartMetric _metric = ChartMetric.Latency;
    private bool _fullScale;
    private bool _plotGateway = true;
    private bool _plotUpstream = true;
    private bool _plotInternet = true;
    private bool _windowStats = true;

    public SessionReviewViewModel(RecordedSessionData data, TimeZoneInfo? zone = null)
    {
        _data = data ?? throw new ArgumentNullException(nameof(data));
        Zone = zone ?? TimeZoneInfo.Local;
        var times = data.Measurements.Select(m => m.SentUtc).Concat(data.Events.Select(e => e.AtUtc)).Concat(data.Outages.Select(o => o.StartUtc)).ToArray();
        _origin = times.Length == 0 ? data.Session.StartUtc : new[] { data.Session.StartUtc, times.Min() }.Min();
        var last = new[] { data.Session.EndUtc ?? data.Session.StartUtc }
            .Concat(times)
            .Concat(data.Outages.Where(o => o.EndUtc is not null).Select(o => o.EndUtc!.Value))
            .Max();
        _duration = Max(last - _origin, TimeSpan.FromSeconds(1));
        _byProbe = data.Measurements.GroupBy(m => m.Probe).ToDictionary(g => g.Key, g => g.OrderBy(m => m.SentUtc).ThenBy(m => m.Sequence).ToArray());

        Gateway = Series("Gateway");
        Upstream = Series("Upstream");
        Internet = Series("Internet");
        Events = new ChartEventLog(Math.Max(1, data.Events.Count + 1));
        foreach (var e in data.Events)
        {
            Events.Add(new ChartEvent(e.AtUtc - _origin, ParseKind(e.Kind), e.Text, e.Probe, e.Detail, e.Evidence, e.Interface, e.Protocol, e.Count));
        }

        Flags = OutageFlags(data);
        Outages = new OutageLog(Math.Max(1, data.Outages.Count + 1));
        foreach (var (row, flag) in data.Outages.Zip(Flags))
        {
            Outages.Restore(ToSpan(row, flag));
        }

        _start = TimeSpan.Zero;
        _end = _duration;
        ZoomInCommand = new RelayCommand(() => SetWindow(Center - (Window / 4), Center + (Window / 4)), () => Window > TimeSpan.FromSeconds(20));
        ZoomOutCommand = new RelayCommand(() => SetWindow(Center - Window, Center + Window), () => Window < _duration);
        PanLeftCommand = new RelayCommand(() => SetWindow(_start - (Window / 2), _end - (Window / 2)), () => _start > TimeSpan.Zero);
        PanRightCommand = new RelayCommand(() => SetWindow(_start + (Window / 2), _end + (Window / 2)), () => _end < _duration);
        FullRangeCommand = new RelayCommand(() => SetWindow(TimeSpan.Zero, _duration), () => Window < _duration);
    }

    public TimeZoneInfo Zone { get; }

    public RecordingSessionInfo Session => _data.Session;

    public ChartSeries Gateway { get; }

    public ChartSeries Upstream { get; }

    public ChartSeries Internet { get; }

    public ChartEventLog Events { get; }

    public OutageLog Outages { get; }

    /// <summary>Per stored outage row (same order): legacy / uncertainty flag, or null.</summary>
    public IReadOnlyList<string?> Flags { get; }

    public TimeSpan Duration => _duration;

    public TimeSpan RangeStart => _start;

    public TimeSpan RangeEnd => _end;

    /// <summary>The chart's "now" is the end of the session (an Open span is drawn to there, never beyond).</summary>
    public TimeSpan ChartNow => _duration;

    public TimeSpan Window => _end - _start;

    private TimeSpan Center => _start + (Window / 2);

    public RelayCommand ZoomInCommand { get; }

    public RelayCommand ZoomOutCommand { get; }

    public RelayCommand PanLeftCommand { get; }

    public RelayCommand PanRightCommand { get; }

    public RelayCommand FullRangeCommand { get; }

    public IReadOnlyList<ChartMetric> MetricChoices { get; } = [ChartMetric.Latency, ChartMetric.Jitter, ChartMetric.Loss];

    public ChartMetric Metric { get => _metric; set => SetProperty(ref _metric, value); }

    public bool FullScale { get => _fullScale; set => SetProperty(ref _fullScale, value); }

    public bool PlotGateway { get => _plotGateway; set { if (SetProperty(ref _plotGateway, value)) { OnPropertyChanged(nameof(NothingPlotted)); } } }

    public bool PlotUpstream { get => _plotUpstream; set { if (SetProperty(ref _plotUpstream, value)) { OnPropertyChanged(nameof(NothingPlotted)); } } }

    public bool PlotInternet { get => _plotInternet; set { if (SetProperty(ref _plotInternet, value)) { OnPropertyChanged(nameof(NothingPlotted)); } } }

    public bool NothingPlotted => !_plotGateway && !_plotUpstream && !_plotInternet;

    /// <summary>Statistics over the visible window (true) or the whole session (false).</summary>
    public bool WindowStats { get => _windowStats; set { if (SetProperty(ref _windowStats, value)) { RaiseStats(); } } }

    public Func<TimeSpan, string> TimeFormatter => t => Local(_origin + t).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public string RangeText => $"{Local(_origin + _start):yyyy-MM-dd HH:mm:ss} → {Local(_origin + _end):HH:mm:ss} · {Span(Window)}"
        + (Window >= _duration ? " · whole session" : string.Empty);

    public string StatsScopeText => _windowStats ? "Visible window" : "Whole session";

    public IReadOnlyList<ProbeReviewStats> Stats
    {
        get
        {
            var from = _windowStats ? _origin + _start : DateTimeOffset.MinValue;
            var to = _windowStats ? _origin + _end : DateTimeOffset.MaxValue;
            return ProbeOrder.Concat(_byProbe.Keys.Except(ProbeOrder)).Where(_byProbe.ContainsKey)
                .Select(p => Compute(p, _byProbe[p].Where(m => m.SentUtc >= from && m.SentUtc <= to).ToArray())).ToArray();
        }
    }

    public string Title => _data.Session.Name;

    public string Summary
    {
        get
        {
            var s = _data.Session;
            var state = s.State switch
            {
                RecordingSessionState.Recording => $"recording — read-only snapshot at {Local(_data.SnapshotUtc):HH:mm:ss}",
                RecordingSessionState.Interrupted => "interrupted (the application ended without finalizing; the end time is the last item written)",
                _ => "finalized" + (s.EndReason is { } r ? $" ({r})" : string.Empty),
            };
            var parts = new List<string>
            {
                $"{Local(s.StartUtc):yyyy-MM-dd HH:mm:ss} → {(s.EndUtc is { } e ? Local(e).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "…")} · {Span(_duration)} · {state}",
                $"Interface {s.InterfaceName ?? "—"} · {s.Measurements} measurements · {s.Events} events · {_data.Outages.Count} outage rows",
            };
            if (s.IsImported)
            {
                parts.Add($"Imported {(s.ImportedUtc is { } at ? Local(at).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : string.Empty)} from {s.SourceApp ?? "a session file"} (source id {s.SourceSessionId})");
            }

            if (s.PreRoll > TimeSpan.Zero)
            {
                parts.Add($"Pre-roll requested: up to {s.PreRoll.TotalSeconds:0} s from memory (marked)");
            }

            if (s.Lost > 0 || _data.Gaps.Count > 0)
            {
                parts.Add($"{s.Lost} items not recorded (writer gaps: {_data.Gaps.Count}) — shown as gaps, not as failures");
            }

            if (_data.Truncated)
            {
                parts.Add($"Showing the first {_data.Measurements.Count} of {_data.StoredMeasurements} measurements (review limit)");
            }

            parts.Add("Times in local time; stored in UTC on the session's time base (a wall-clock change during recording is not reflected).");
            return string.Join("\n", parts);
        }
    }

    /// <summary>Incidents (from the recorded events), outage rows as stored with their flags, and writer gaps.</summary>
    public IReadOnlyList<string> IncidentLines
    {
        get
        {
            var lines = new List<string>();
            foreach (var (row, flag) in _data.Outages.Zip(Flags))
            {
                var end = row.EndUtc is { } e ? $"{Local(e):HH:mm:ss} ({Span(e - row.StartUtc)}, {row.EndKind})" : "end not recorded";
                lines.Add($"Outage {row.Kind} · {Local(row.StartUtc):HH:mm:ss.fff} → {end}{(flag is null ? string.Empty : " · ⚠ " + flag)}\nEvidence: {row.Evidence}");
            }

            foreach (var incident in IncidentBuilder.Build(Events.All(), ProbeOrder))
            {
                lines.Add($"{TimeFormatter(incident.Start)}{(incident.End is { } end ? $" – {TimeFormatter(end)[11..]} ({Span(end - incident.Start)})" : " · end not observed")}"
                    + $"{(incident.Affected.Count > 0 ? " · " + string.Join(", ", incident.Affected) : string.Empty)}\nObserved: {incident.Observed}\nPossibly: {incident.Interpretation}");
            }

            foreach (var gap in _data.Gaps)
            {
                lines.Add($"Writer gap · {Local(gap.FromUtc):HH:mm:ss} → {Local(gap.ToUtc):HH:mm:ss} · {gap.Items} items not recorded ({gap.Reason}) — not network failures");
            }

            return lines;
        }
    }

    /// <summary>Measurements of the visible window (CSV of the window) or all (whole session).</summary>
    public IReadOnlyList<RecordedMeasurement> MeasurementsIn(bool window) => window
        ? _data.Measurements.Where(m => m.SentUtc >= _origin + _start && m.SentUtc <= _origin + _end).ToArray()
        : _data.Measurements;

    public IReadOnlyList<RecordedEvent> EventsIn(bool window) => window
        ? _data.Events.Where(e => e.AtUtc >= _origin + _start && e.AtUtc <= _origin + _end).ToArray()
        : _data.Events;

    public IReadOnlyList<RecordedOutage> OutagesIn(bool window) => window
        ? _data.Outages.Where(o => o.StartUtc <= _origin + _end && (o.EndUtc ?? _origin + _duration) >= _origin + _start).ToArray()
        : _data.Outages;

    public IReadOnlyList<RecordingGap> GapsIn(bool window) => window
        ? _data.Gaps.Where(g => g.FromUtc <= _origin + _end && g.ToUtc >= _origin + _start).ToArray()
        : _data.Gaps;

    public void SetWindow(TimeSpan start, TimeSpan end)
    {
        var length = Min(Max(end - start, TimeSpan.FromSeconds(10)), _duration);
        start = Max(TimeSpan.Zero, Min(start, _duration - length));
        _start = start;
        _end = start + length;
        OnPropertyChanged(nameof(RangeStart));
        OnPropertyChanged(nameof(RangeEnd));
        OnPropertyChanged(nameof(Window));
        OnPropertyChanged(nameof(RangeText));
        RaiseStats();
        ZoomInCommand.RaiseCanExecuteChanged();
        ZoomOutCommand.RaiseCanExecuteChanged();
        PanLeftCommand.RaiseCanExecuteChanged();
        PanRightCommand.RaiseCanExecuteChanged();
        FullRangeCommand.RaiseCanExecuteChanged();
    }

    private void RaiseStats()
    {
        OnPropertyChanged(nameof(Stats));
        OnPropertyChanged(nameof(StatsScopeText));
    }

    private ChartSeries Series(string probe)
    {
        var rows = _byProbe.TryGetValue(probe, out var list) ? list : [];
        var series = new ChartSeries(Math.Max(16, rows.Length + 1));
        foreach (var run in Runs(rows))
        {
            series.Append(run[0].ContextId, run.Select(m => new FinalizedSample(m.Sequence, m.SentUtc - _origin,
                // an "answered" row without a round-trip time cannot be drawn as one: shown as a local error, never as 0 ms
                Outcome(m.Outcome) == ProbeOutcome.Success && m.RoundTripMs is null ? ProbeOutcome.LocalError : Outcome(m.Outcome),
                m.RoundTripMs is { } rtt ? TimeSpan.FromMilliseconds(rtt) : null)).ToArray());
        }

        return series;
    }

    /// <summary>Consecutive measurements of one context (a context change starts a new segment — never one line across).</summary>
    private static IEnumerable<RecordedMeasurement[]> Runs(RecordedMeasurement[] rows)
    {
        var start = 0;
        for (var i = 1; i <= rows.Length; i++)
        {
            if (i == rows.Length || rows[i].ContextId != rows[start].ContextId)
            {
                if (i > start)
                {
                    yield return rows[start..i];
                }

                start = i;
            }
        }
    }

    internal static ProbeReviewStats Compute(string probe, IReadOnlyList<RecordedMeasurement> rows)
    {
        var measured = rows.Where(m => Outcome(m.Outcome) is not (ProbeOutcome.Cancelled or ProbeOutcome.LocalError)).ToArray();
        var answered = measured.Where(m => Outcome(m.Outcome) == ProbeOutcome.Success && m.RoundTripMs is not null).ToArray();
        var failed = measured.Count(m => Outcome(m.Outcome) != ProbeOutcome.Success);
        var local = rows.Count(m => Outcome(m.Outcome) == ProbeOutcome.LocalError);
        var rtts = answered.Select(m => m.RoundTripMs!.Value).Order().ToArray();
        double? jitter = null;
        var deltas = new List<double>();
        for (var i = 1; i < answered.Length; i++)
        {
            if (answered[i].ContextId == answered[i - 1].ContextId)
            {
                deltas.Add(Math.Abs(answered[i].RoundTripMs!.Value - answered[i - 1].RoundTripMs!.Value));
            }
        }

        if (deltas.Count > 0)
        {
            jitter = deltas.Average();
        }

        var denominator = answered.Length + failed;
        return new ProbeReviewStats(
            probe,
            string.Join(", ", rows.Select(m => m.Target).Distinct()),
            measured.Length + local,
            answered.Length,
            failed,
            local,
            denominator > 0 ? 100.0 * failed / denominator : null,
            rtts.Length > 0 ? rtts[0] : null,
            rtts.Length > 0 ? rtts.Average() : null,
            rtts.Length > 0 ? rtts[(int)Math.Clamp(Math.Ceiling(0.95 * rtts.Length) - 1, 0, rtts.Length - 1)] : null,
            rtts.Length > 0 ? rtts[^1] : null,
            jitter);
    }

    internal static IReadOnlyList<string?> OutageFlags(RecordedSessionData data)
    {
        var rows = data.Outages;
        var flags = new string?[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var notes = new List<string>();
            if (row.EndKind == "Open")
            {
                notes.Add(data.Session.State switch
                {
                    RecordingSessionState.Finalized => "legacy m4 row: end not recorded although the recording was finalized (written before the m4.1 fix; kept as recorded)",
                    RecordingSessionState.Interrupted => "end not observed: the recording was interrupted",
                    _ => "still open in this snapshot",
                });
            }

            if (rows.Where((other, j) => j != i && Math.Abs((other.StartUtc - row.StartUtc).TotalMilliseconds) < 2).Any())
            {
                notes.Add("possibly the same interruption as another row starting within 2 ms (legacy m4 duplicate) — not merged");
            }

            flags[i] = notes.Count == 0 ? null : string.Join("; ", notes);
        }

        return flags;
    }

    private OutageSpan ToSpan(RecordedOutage row, string? flag)
    {
        var kind = Enum.TryParse<OutageKind>(row.Kind, out var k) ? k : OutageKind.LinkDown;
        var end = Enum.TryParse<OutageEnd>(row.EndKind, out var e) ? e : OutageEnd.Open;
        var span = new OutageSpan(row.StartUtc - _origin, kind, row.Interface, row.StartObserved, row.Evidence);
        return end == OutageEnd.Open
            // an Open row in a completed recording: drawn to the end of the session as "end not observed" — never a recovery
            ? span with { End = _duration, EndKind = OutageEnd.ObservationEnded, EndReason = flag ?? "end not recorded" }
            : span with { End = row.EndUtc is { } at ? at - _origin : _duration, EndKind = end, EndReason = row.EndReason };
    }

    private static ChartEventKind ParseKind(string kind) =>
        Enum.TryParse<ChartEventKind>(kind, out var parsed) && Enum.IsDefined(parsed) && !kind.All(char.IsAsciiDigit) ? parsed : ChartEventKind.UserAction;

    private static ProbeOutcome Outcome(string outcome) =>
        Enum.TryParse<ProbeOutcome>(outcome, out var parsed) && Enum.IsDefined(parsed) ? parsed : ProbeOutcome.LocalError;

    private DateTime Local(DateTimeOffset utc) => TimeZoneInfo.ConvertTime(utc, Zone).DateTime;

    internal static string Span(TimeSpan span) => span.TotalHours >= 1
        ? string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours} h {span.Minutes:00} min")
        : span.TotalMinutes >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalMinutes} min {span.Seconds:00} s")
            : string.Create(CultureInfo.InvariantCulture, $"{span.TotalSeconds:0.#} s");

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
