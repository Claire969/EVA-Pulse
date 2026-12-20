using System.Globalization;
using EvaPulse.Core.Models;
using EvaPulse.Core.Recording;
using EvaPulse.Core.Statistics;
using EvaPulse.Presentation.Chart;

namespace EvaPulse.Presentation.Sessions;

/// <summary>Per-probe figures over the reviewed scope (definitions: <see cref="RecordedProbeStats"/>), formatted for the table.</summary>
public sealed record ProbeReviewStats(string Probe, string Target, long Sent, long Received, long Failed, long LocalErrors, double? LossPercent,
    double? MinMs, double? AvgMs, double? P95Ms, double? MaxMs, double? JitterMs)
{
    public static ProbeReviewStats From(RecordedProbeStats s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return new(s.Probe, string.Join(", ", s.Targets), s.Sent, s.Answered, s.Failed, s.LocalErrors, s.LossPercent, s.MinMs, s.AvgMs, s.P95Ms, s.MaxMs, s.JitterMs);
    }

    public string SentText => Count(Sent);

    public string ReceivedText => Count(Received);

    public string FailedText => Count(Failed);

    public string LocalErrorsText => Count(LocalErrors);

    public string LossText => LossPercent is { } loss ? loss.ToString(loss > 0 && loss < 0.1 ? "0.000" : "0.0#", CultureInfo.InvariantCulture) + " %" : "—";

    public string MinText => Ms(MinMs);

    public string AvgText => Ms(AvgMs);

    public string P95Text => P95Ms is null && Received > 0 ? "n/a" : Ms(P95Ms);

    public string MaxText => Ms(MaxMs);

    public string JitterText => Ms(JitterMs);

    public string LatencyText => AvgMs is null ? "—" : $"{MinText} / {AvgText} / {P95Text} / {MaxText}";

    public string CountsText => string.Create(CultureInfo.InvariantCulture,
        $"{Sent} sent · {Received} answered · {Failed} failed{(LocalErrors > 0 ? $" · {LocalErrors} local errors (not loss)" : string.Empty)}");

    private static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static string Ms(double? value) => value is { } v ? v.ToString(v >= 100 ? "0" : "0.0#", CultureInfo.InvariantCulture) + " ms" : "—";
}

/// <summary>Review sizes (defaults: about a wide chart; raw up to about 2 h at the default 8 attempts/s).</summary>
public sealed record SessionReviewOptions
{
    public int Buckets { get; init; } = 1600;

    public int RawLimit { get; init; } = 60_000;

    public int MaxEvents { get; init; } = 20_000;
}

/// <summary>
/// 6.5-m5 / m5.1 — offline review of one recorded session with the Pulsator's timeline primitives (no monitoring engine,
/// no probe, no traffic). m5.1: nothing is loaded whole. The overview gives the session's true first / last times, outage
/// rows and gaps; the visible window is then read from the archive (one snapshot per window, cancellable — a newer
/// window cancels the previous one):
/// <list type="bullet">
/// <item><b>Raw</b> when the window holds at most <see cref="SessionReviewOptions.RawLimit"/> measurements: every attempt,
/// drawn like the live chart.</item>
/// <item><b>Reduced</b> otherwise: per probe and time bucket, the real lowest and highest latency, jitter and trailing loss
/// (at their real times), every measured failure counted, local errors, context changes and holes as breaks — never a
/// line across an outage, pause, writer gap or context change, nothing interpolated. Zoom in to reach single attempts.</item>
/// <item><b>Figures</b> are exact over every stored measurement of the window (or of the whole session), never computed
/// from the drawn points. Outage spans, pauses, writer gaps and local errors are not loss; a missing RTT is never 0.</item>
/// <item>Outage rows are shown as stored. A row still Open in a finalized session is flagged as a legacy m4 row (end not
/// recorded), one in an interrupted session as "end not observed", rows within 2 ms of each other as a possible legacy
/// duplicate — never merged, deleted or given a recovery.</item>
/// </list>
/// Time axis: real local clock times on the session's time base (UTC kept in the data).
/// </summary>
public sealed class SessionReviewViewModel : ObservableObject
{
    private static readonly TimeSpan MinimumWindow = TimeSpan.FromSeconds(10);
    private readonly RecordingOverview _overview;
    private readonly Func<RecordingWindowRequest, CancellationToken, Task<RecordedWindow?>> _load;
    private readonly SessionReviewOptions _options;
    private readonly DateTimeOffset _origin;
    private readonly TimeSpan _duration;
    private CancellationTokenSource? _loading;
    private RecordedWindow? _window;
    private RecordedWindow? _whole;
    private Dictionary<ChartMetric, (ChartSeries Gateway, ChartSeries Upstream, ChartSeries Internet)>? _reducedSeries;
    private (ChartSeries Gateway, ChartSeries Upstream, ChartSeries Internet) _rawSeries;
    private TimeSpan _start;
    private TimeSpan _end;
    private ChartMetric _metric = ChartMetric.Latency;
    private bool _fullScale;
    private bool _plotGateway = true;
    private bool _plotUpstream = true;
    private bool _plotInternet = true;
    private bool _windowStats = true;
    private bool _isLoading;
    private string? _loadError;
    private TimeSpan _gatewayInterval = TimeSpan.FromMilliseconds(200);
    private TimeSpan _upstreamInterval = TimeSpan.FromSeconds(1);
    private TimeSpan _internetInterval = TimeSpan.FromMilliseconds(500);

    public SessionReviewViewModel(RecordingOverview overview, Func<RecordingWindowRequest, CancellationToken, Task<RecordedWindow?>> load,
        SessionReviewOptions? options = null, TimeZoneInfo? zone = null)
    {
        _overview = overview ?? throw new ArgumentNullException(nameof(overview));
        _load = load ?? throw new ArgumentNullException(nameof(load));
        _options = options ?? new SessionReviewOptions();
        Zone = zone ?? TimeZoneInfo.Local;
        _origin = overview.FirstUtc;
        _duration = Max(overview.LastUtc - overview.FirstUtc, TimeSpan.FromSeconds(1));
        _rawSeries = (new ChartSeries(16), new ChartSeries(16), new ChartSeries(16));
        Events = new ChartEventLog(1);

        Flags = OutageFlags(overview.Session, overview.Outages);
        Outages = new OutageLog(Math.Max(1, overview.Outages.Count + 1));
        foreach (var (row, flag) in overview.Outages.Zip(Flags))
        {
            Outages.Restore(ToSpan(row, flag));
        }

        _start = TimeSpan.Zero;
        _end = _duration;
        ZoomInCommand = new RelayCommand(() => SetWindow(Center - (Window / 4), Center + (Window / 4)), () => Window > MinimumWindow * 2);
        ZoomOutCommand = new RelayCommand(() => SetWindow(Center - Window, Center + Window), () => Window < _duration);
        PanLeftCommand = new RelayCommand(() => SetWindow(_start - (Window / 2), _end - (Window / 2)), () => _start > TimeSpan.Zero);
        PanRightCommand = new RelayCommand(() => SetWindow(_start + (Window / 2), _end + (Window / 2)), () => _end < _duration);
        FullRangeCommand = new RelayCommand(() => SetWindow(TimeSpan.Zero, _duration), () => Window < _duration);
        LastHourCommand = new RelayCommand(() => SetWindow(_duration - TimeSpan.FromHours(1), _duration), () => _duration > TimeSpan.FromHours(1));
        CurrentLoad = Task.CompletedTask;
    }

    public TimeZoneInfo Zone { get; }

    public RecordingSessionInfo Session => _overview.Session;

    public RecordingOverview Overview => _overview;

    /// <summary>The visible window as loaded (null before the first load).</summary>
    public RecordedWindow? LoadedWindow => _window;

    /// <summary>The latest window load (tests and the view can await it).</summary>
    public Task CurrentLoad { get; private set; }

    public ChartSeries Gateway => Pick().Gateway;

    public ChartSeries Upstream => Pick().Upstream;

    public ChartSeries Internet => Pick().Internet;

    /// <summary>Line-break rule per probe: the observed cadence (raw window) or the window itself (a reduced window marks its holes).</summary>
    public TimeSpan GatewayInterval => _gatewayInterval;

    public TimeSpan UpstreamInterval => _upstreamInterval;

    public TimeSpan InternetInterval => _internetInterval;

    public ChartEventLog Events { get; private set; }

    public OutageLog Outages { get; }

    /// <summary>Per stored outage row (same order): legacy / uncertainty flag, or null.</summary>
    public IReadOnlyList<string?> Flags { get; }

    public TimeSpan Duration => _duration;

    public TimeSpan RangeStart => _start;

    public TimeSpan RangeEnd => _end;

    /// <summary>The chart's "now" is the end of the session (an Open span is drawn to there, never beyond).</summary>
    public TimeSpan ChartNow => _duration;

    public TimeSpan Window => _end - _start;

    public RecordingRange VisibleRange => new(_origin + _start, _origin + _end);

    public RecordingRange WholeRange => _overview.Whole;

    private TimeSpan Center => _start + (Window / 2);

    public RelayCommand ZoomInCommand { get; }

    public RelayCommand ZoomOutCommand { get; }

    public RelayCommand PanLeftCommand { get; }

    public RelayCommand PanRightCommand { get; }

    public RelayCommand FullRangeCommand { get; }

    public RelayCommand LastHourCommand { get; }

    public IReadOnlyList<ChartMetric> MetricChoices { get; } = [ChartMetric.Latency, ChartMetric.Jitter, ChartMetric.Loss];

    public ChartMetric Metric
    {
        get => _metric;
        set
        {
            if (SetProperty(ref _metric, value))
            {
                RaiseSeries();
                OnPropertyChanged(nameof(MetricText));
            }
        }
    }

    public string MetricText => ChartMetrics.Definition(_metric);

    public bool FullScale { get => _fullScale; set => SetProperty(ref _fullScale, value); }

    public bool PlotGateway { get => _plotGateway; set { if (SetProperty(ref _plotGateway, value)) { OnPropertyChanged(nameof(NothingPlotted)); } } }

    public bool PlotUpstream { get => _plotUpstream; set { if (SetProperty(ref _plotUpstream, value)) { OnPropertyChanged(nameof(NothingPlotted)); } } }

    public bool PlotInternet { get => _plotInternet; set { if (SetProperty(ref _plotInternet, value)) { OnPropertyChanged(nameof(NothingPlotted)); } } }

    public bool NothingPlotted => !_plotGateway && !_plotUpstream && !_plotInternet;

    /// <summary>Statistics over the visible window (true) or the whole session (false).</summary>
    public bool WindowStats { get => _windowStats; set { if (SetProperty(ref _windowStats, value)) { RaiseStats(); } } }

    public bool IsLoading { get => _isLoading; private set => SetProperty(ref _isLoading, value); }

    public string? LoadError { get => _loadError; private set => SetProperty(ref _loadError, value); }

    public Func<TimeSpan, string> TimeFormatter => t => Local(_origin + t).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

    /// <summary>Real clock labels for the review chart's time axis.</summary>
    public Func<TimeSpan, TimeSpan, int, IReadOnlyList<AxisTick>> AxisTicks => (start, end, max) => HistoricalAxis.Ticks(_origin, Zone, start, end, max);

    public string RangeText => Window >= _duration
        ? $"Whole session · {Local(_origin):yyyy-MM-dd HH:mm:ss} → {Local(_origin + _duration):yyyy-MM-dd HH:mm:ss} · {Span(_duration)}"
        : $"Visible {Local(_origin + _start):yyyy-MM-dd HH:mm:ss} → {Local(_origin + _end):yyyy-MM-dd HH:mm:ss} · {Span(Window)} of {Span(_duration)}";

    /// <summary>What the chart shows (raw / reduced), so a reduced window is never mistaken for single attempts.</summary>
    public string DetailText => _window switch
    {
        null when _isLoading => "Reading the recorded measurements…",
        null => string.Empty,
        { IsRaw: true } w => string.Create(CultureInfo.InvariantCulture, $"Every attempt shown ({w.Measurements:N0} measurements in view)."),
        { } w => string.Create(CultureInfo.InvariantCulture,
            $"{w.Measurements:N0} measurements in view, drawn as {Span(w.BucketWidth)} buckets: real lowest / highest values and every failure kept — zoom in for single attempts."),
    } + (_window is { EventsTruncated: true } t ? string.Create(CultureInfo.InvariantCulture, $" Showing the first {t.Events.Count:N0} of {t.EventsInRange:N0} events of this range.") : string.Empty);

    public string StatsScopeText => _windowStats ? "Visible window" : "Whole session";

    public IReadOnlyList<ProbeReviewStats> Stats => ((_windowStats ? _window : _whole) ?? _whole)?.Stats.Select(ProbeReviewStats.From).ToArray() ?? [];

    public bool HasStats => Stats.Count > 0;

    public string Title => _overview.Session.Name;

    public string Summary
    {
        get
        {
            var s = _overview.Session;
            var state = s.State switch
            {
                RecordingSessionState.Recording => $"recording — read-only snapshot at {Local(_overview.SnapshotUtc):HH:mm:ss}",
                RecordingSessionState.Interrupted => "interrupted (the application ended without finalizing; the end time is the last item written)",
                _ => "finalized" + (s.EndReason is { } r ? $" ({r})" : string.Empty),
            };
            var parts = new List<string>
            {
                $"{Local(s.StartUtc):yyyy-MM-dd HH:mm:ss} → {(s.EndUtc is { } e ? Local(e).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "…")} · {Span(_duration)} · {state}",
                string.Create(CultureInfo.InvariantCulture,
                    $"Interface {s.InterfaceName ?? "—"} · {_overview.Counts.Measurements:N0} measurements · {_overview.Counts.Events:N0} events · {_overview.Counts.Outages:N0} outage rows"),
            };
            if (s.IsImported)
            {
                parts.Add($"Imported {(s.ImportedUtc is { } at ? Local(at).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : string.Empty)} from {s.SourceApp ?? "a session file"} (source id {s.SourceSessionId})");
            }

            if (s.PreRoll > TimeSpan.Zero)
            {
                parts.Add($"Pre-roll requested: up to {s.PreRoll.TotalSeconds:0} s from memory (marked)");
            }

            if (s.Lost > 0 || _overview.Counts.Gaps > 0)
            {
                parts.Add($"{s.Lost} items not recorded (writer gaps: {_overview.Counts.Gaps}) — shown as gaps, not as failures");
            }

            if (_overview.OutagesTruncated || _overview.GapsTruncated)
            {
                parts.Add($"Only the first {_overview.Outages.Count} outage rows / {_overview.Gaps.Count} gaps are listed (all are exported)");
            }

            if (!_overview.IndexedRanges)
            {
                parts.Add("This database has not been upgraded yet (the next recording does it): long sessions are read more slowly");
            }

            parts.Add($"Times in local time ({Zone.StandardName}); stored in UTC on the session's time base.");
            return string.Join("\n", parts);
        }
    }

    /// <summary>Incidents of the whole session (recorded events), outage rows as stored with their flags, and writer gaps.</summary>
    public IReadOnlyList<string> IncidentLines { get; private set; } = [];

    public bool HasIncidents => IncidentLines.Count > 0;

    /// <summary>An empty incident list says so (never an unreadable or blank pane).</summary>
    public bool ShowIncidentsEmpty => !HasIncidents;

    public string IncidentsEmptyText => _whole is null ? "Reading…" : "No incident, outage or writer gap recorded in this session.";

    /// <summary>Loads the whole session (overview figures and incidents). Call once after construction.</summary>
    public Task InitializeAsync() => Load(TimeSpan.Zero, _duration);

    public void SetWindow(TimeSpan start, TimeSpan end)
    {
        var length = Min(Max(end - start, MinimumWindow), _duration);
        start = Max(TimeSpan.Zero, Min(start, _duration - length));
        _start = start;
        _end = start + length;
        OnPropertyChanged(nameof(RangeStart));
        OnPropertyChanged(nameof(RangeEnd));
        OnPropertyChanged(nameof(Window));
        OnPropertyChanged(nameof(RangeText));
        ZoomInCommand.RaiseCanExecuteChanged();
        ZoomOutCommand.RaiseCanExecuteChanged();
        PanLeftCommand.RaiseCanExecuteChanged();
        PanRightCommand.RaiseCanExecuteChanged();
        FullRangeCommand.RaiseCanExecuteChanged();
        _ = Load(_start, _end);
    }

    private Task Load(TimeSpan start, TimeSpan end)
    {
        if (_whole is not null && start == TimeSpan.Zero && end >= _duration)
        {
            _loading?.Cancel();
            Apply(_whole); // the whole session was read once: no second read
            return CurrentLoad = Task.CompletedTask;
        }

        _loading?.Cancel();
        var cts = _loading = new CancellationTokenSource();
        var request = new RecordingWindowRequest(new RecordingRange(_origin + start, _origin + end), _options.Buckets, _options.RawLimit, _options.MaxEvents);
        return CurrentLoad = Run(request, cts);
    }

    private async Task Run(RecordingWindowRequest request, CancellationTokenSource cts)
    {
        IsLoading = true;
        LoadError = null;
        OnPropertyChanged(nameof(DetailText));
        try
        {
            var window = await _load(request, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            if (window is null)
            {
                LoadError = "This session no longer exists.";
                return;
            }

            if (_whole is null && request.Range.FromUtc <= _origin && request.Range.ToUtc >= _origin + _duration)
            {
                _whole = window;
                Events = Log(window.Events);
                OnPropertyChanged(nameof(Events));
                IncidentLines = BuildIncidents(window);
                OnPropertyChanged(nameof(IncidentLines));
                OnPropertyChanged(nameof(HasIncidents));
                OnPropertyChanged(nameof(ShowIncidentsEmpty));
                OnPropertyChanged(nameof(IncidentsEmptyText));
            }

            Apply(window);
        }
        catch (OperationCanceledException)
        {
            // a newer window replaced this one
        }
        catch (RecordingStorageException ex)
        {
            LoadError = $"The measurements could not be read: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_loading, cts))
            {
                IsLoading = false;
                OnPropertyChanged(nameof(DetailText));
            }
        }
    }

    private void Apply(RecordedWindow window)
    {
        _window = window;
        if (window.IsRaw)
        {
            _reducedSeries = null;
            _rawSeries = (RawSeries(window.Raw!, "Gateway", ref _gatewayInterval), RawSeries(window.Raw!, "Upstream", ref _upstreamInterval),
                RawSeries(window.Raw!, "Internet", ref _internetInterval));
        }
        else
        {
            _reducedSeries = MetricChoices.ToDictionary(m => m, m => (Reduced(window, "Gateway", m), Reduced(window, "Upstream", m), Reduced(window, "Internet", m)));
            _gatewayInterval = _upstreamInterval = _internetInterval = Max(window.Range.Length, TimeSpan.FromSeconds(1)); // breaks are explicit
        }

        if (!ReferenceEquals(window, _whole) && (_whole is null || _whole.EventsTruncated))
        {
            Events = Log(window.Events); // the whole session's events were bounded: show this window's own
            OnPropertyChanged(nameof(Events));
        }

        OnPropertyChanged(nameof(LoadedWindow));
        OnPropertyChanged(nameof(GatewayInterval));
        OnPropertyChanged(nameof(UpstreamInterval));
        OnPropertyChanged(nameof(InternetInterval));
        OnPropertyChanged(nameof(DetailText));
        RaiseSeries();
        RaiseStats();
    }

    private (ChartSeries Gateway, ChartSeries Upstream, ChartSeries Internet) Pick() =>
        _reducedSeries is { } reduced ? reduced[_metric] : _rawSeries;

    private void RaiseSeries()
    {
        OnPropertyChanged(nameof(Gateway));
        OnPropertyChanged(nameof(Upstream));
        OnPropertyChanged(nameof(Internet));
    }

    private void RaiseStats()
    {
        OnPropertyChanged(nameof(Stats));
        OnPropertyChanged(nameof(HasStats));
        OnPropertyChanged(nameof(StatsScopeText));
    }

    private ChartEventLog Log(IReadOnlyList<RecordedEvent> events)
    {
        var log = new ChartEventLog(Math.Max(1, events.Count + 1));
        foreach (var e in events)
        {
            log.Add(new ChartEvent(e.AtUtc - _origin, ParseKind(e.Kind), e.Text, e.Probe, e.Detail, e.Evidence, e.Interface, e.Protocol, e.Count));
        }

        return log;
    }

    /// <summary>Raw window: consecutive measurements of one context (a context change starts a new segment); interval = observed cadence.</summary>
    private ChartSeries RawSeries(IReadOnlyList<RecordedMeasurement> all, string probe, ref TimeSpan interval)
    {
        var rows = all.Where(m => m.Probe == probe).ToArray();
        var series = new ChartSeries(Math.Max(16, rows.Length + 1));
        var minimum = long.MaxValue;
        for (var i = 1; i < rows.Length; i++)
        {
            var delta = (rows[i].SentUtc - rows[i - 1].SentUtc).Ticks;
            if (delta > 0 && rows[i].ContextId == rows[i - 1].ContextId)
            {
                minimum = Math.Min(minimum, delta);
            }
        }

        if (minimum != long.MaxValue)
        {
            interval = TimeSpan.FromTicks(minimum);
        }

        var start = 0;
        for (var i = 1; i <= rows.Length; i++)
        {
            if (i == rows.Length || rows[i].ContextId != rows[start].ContextId)
            {
                if (i > start)
                {
                    var run = rows[start..i];
                    series.Append(run[0].ContextId, run.Select(m => new FinalizedSample(m.Sequence, m.SentUtc - _origin,
                        // an "answered" row without a round-trip time cannot be drawn as one: shown as a local error, never as 0 ms
                        Outcome(m.Outcome) == ProbeOutcome.Success && m.RoundTripMs is null ? ProbeOutcome.LocalError : Outcome(m.Outcome),
                        m.RoundTripMs is { } rtt ? TimeSpan.FromMilliseconds(rtt) : null)).ToArray());
                }

                start = i;
            }
        }

        return series;
    }

    /// <summary>Reduced window: the metric's real extremes per bucket plus counted failure / local-error marks.</summary>
    private ChartSeries Reduced(RecordedWindow window, string probe, ChartMetric metric)
    {
        var kind = metric switch { ChartMetric.Jitter => ReducedPointKind.Jitter, ChartMetric.Loss => ReducedPointKind.Loss, _ => ReducedPointKind.Latency };
        var points = new List<ChartPoint>();
        foreach (var p in window.Reduced)
        {
            if (p.Probe != probe)
            {
                continue;
            }

            var at = p.AtUtc - _origin;
            ChartPoint? point = p.Kind switch
            {
                _ when p.Kind == kind => new ChartPoint(at, p.Value, ChartPointKind.Success, p.ContextId, 1, p.BreakBefore),
                ReducedPointKind.Failure => new ChartPoint(at, null, ChartPointKind.Loss, p.ContextId, p.Count),
                ReducedPointKind.LocalError => new ChartPoint(at, null, ChartPointKind.LocalError, p.ContextId, p.Count),
                ReducedPointKind.ResponseError when metric == ChartMetric.Latency => new ChartPoint(at, p.Value, ChartPointKind.ResponseError, p.ContextId, p.Count),
                _ => null,
            };
            if (point is { } value)
            {
                points.Add(value);
            }
        }

        var series = new ChartSeries(Math.Max(16, points.Count + 1));
        series.Replace(points, preDerived: true);
        return series;
    }

    private IReadOnlyList<string> BuildIncidents(RecordedWindow whole)
    {
        var lines = new List<string>();
        foreach (var (row, flag) in _overview.Outages.Zip(Flags))
        {
            var end = row.EndUtc is { } e ? $"{Local(e):HH:mm:ss} ({Span(e - row.StartUtc)}, {row.EndKind})" : "end not recorded";
            lines.Add($"Outage {row.Kind} · {Local(row.StartUtc):yyyy-MM-dd HH:mm:ss.fff} → {end}{(flag is null ? string.Empty : " · ⚠ " + flag)}\nEvidence: {row.Evidence}");
        }

        foreach (var incident in IncidentBuilder.Build(Log(whole.Events).All(), ["Gateway", "Upstream", "Internet"]))
        {
            lines.Add($"{TimeFormatter(incident.Start)}{(incident.End is { } end ? $" – {Local(_origin + end):HH:mm:ss.fff} ({Span(end - incident.Start)})" : " · end not observed")}"
                + $"{(incident.Affected.Count > 0 ? " · " + string.Join(", ", incident.Affected) : string.Empty)}\nObserved: {incident.Observed}\nPossibly: {incident.Interpretation}");
        }

        foreach (var gap in _overview.Gaps)
        {
            lines.Add($"Writer gap · {Local(gap.FromUtc):yyyy-MM-dd HH:mm:ss} → {Local(gap.ToUtc):HH:mm:ss} · {gap.Items} items not recorded ({gap.Reason}) — not network failures");
        }

        if (whole.EventsTruncated)
        {
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"Incidents are built from the first {whole.Events.Count:N0} of {whole.EventsInRange:N0} recorded events (all are exported)."));
        }

        return lines;
    }

    internal static IReadOnlyList<string?> OutageFlags(RecordingSessionInfo session, IReadOnlyList<RecordedOutage> rows)
    {
        var flags = new string?[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var notes = new List<string>();
            if (row.EndKind == "Open")
            {
                notes.Add(session.State switch
                {
                    RecordingSessionState.Finalized => "legacy m4 row: end not recorded although the recording was finalized (written before the m4.1 fix; kept as recorded)",
                    RecordingSessionState.Interrupted => "end not observed: the recording was interrupted",
                    _ => "still open in this snapshot",
                });
            }

            // rows are ordered by start: a neighbour within 2 ms is enough to know (bounded work for long sessions)
            var near = (i > 0 && Math.Abs((rows[i - 1].StartUtc - row.StartUtc).TotalMilliseconds) < 2)
                || (i + 1 < rows.Count && Math.Abs((rows[i + 1].StartUtc - row.StartUtc).TotalMilliseconds) < 2);
            if (near)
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

    private static ProbeOutcome Outcome(string outcome) => RecordingWindowBuilder.Outcome(outcome);

    private DateTime Local(DateTimeOffset utc) => TimeZoneInfo.ConvertTime(utc, Zone).DateTime;

    internal static string Span(TimeSpan span) => span.TotalDays >= 1
        ? string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalDays} d {span.Hours:00} h {span.Minutes:00} min")
        : span.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours} h {span.Minutes:00} min")
            : span.TotalMinutes >= 1
                ? string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalMinutes} min {span.Seconds:00} s")
                : string.Create(CultureInfo.InvariantCulture, $"{span.TotalSeconds:0.#} s");

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
