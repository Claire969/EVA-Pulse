using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using EvaPulse.Presentation.Chart;

namespace EvaPulse.App.Controls;

/// <summary>
/// Scrolling latency chart drawn into one <see cref="DrawingVisual"/>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Redrawn only when the data, the time window, the size or a visibility toggle changes —
/// about 10 times per second while monitoring, independent of the sampling rate.</item>
/// <item>Min/max per pixel column (<see cref="ChartDecimator"/>): spikes and losses are never hidden.</item>
/// <item>No line across missing data or context changes; timeouts are red marks at the top, never 0 ms;
/// local errors are amber marks at the bottom, never shown as loss.</item>
/// </list>
/// </remarks>
public sealed class LatencyChart : FrameworkElement
{
    private double LeftMargin => Lifeline ? 0 : 52;
    private double RightMargin => Lifeline ? 0 : 10;
    private double TopMargin => Lifeline ? 2 : 10;
    private double BottomMargin => Lifeline ? 2 : 20;

    public static readonly DependencyProperty GatewayProperty = Register(nameof(Gateway), typeof(ChartSeries), null);
    public static readonly DependencyProperty InternetProperty = Register(nameof(Internet), typeof(ChartSeries), null);
    public static readonly DependencyProperty DnsProperty = Register(nameof(Dns), typeof(ChartSeries), null);
    public static readonly DependencyProperty NowProperty = Register(nameof(Now), typeof(TimeSpan), TimeSpan.Zero);
    public static readonly DependencyProperty HistoryProperty = Register(nameof(History), typeof(TimeSpan), TimeSpan.FromMinutes(1));
    public static readonly DependencyProperty IcmpIntervalProperty = Register(nameof(IcmpInterval), typeof(TimeSpan), TimeSpan.FromMilliseconds(200));
    public static readonly DependencyProperty DnsIntervalProperty = Register(nameof(DnsInterval), typeof(TimeSpan), TimeSpan.FromSeconds(1));
    public static readonly DependencyProperty ShowGatewayProperty = Register(nameof(ShowGateway), typeof(bool), true);
    public static readonly DependencyProperty ShowInternetProperty = Register(nameof(ShowInternet), typeof(bool), true);
    public static readonly DependencyProperty ShowDnsProperty = Register(nameof(ShowDns), typeof(bool), true);

    // Phase 6.5 (Pulsator): series colours, per-series cadences (gap detection) and the empty-chart hint.
    public static readonly DependencyProperty GatewayBrushProperty = Register(nameof(GatewayBrush), typeof(Brush), null);
    public static readonly DependencyProperty InternetBrushProperty = Register(nameof(InternetBrush), typeof(Brush), null);
    public static readonly DependencyProperty DnsBrushProperty = Register(nameof(DnsBrush), typeof(Brush), null);
    public static readonly DependencyProperty GatewayIntervalProperty = Register(nameof(GatewayInterval), typeof(TimeSpan?), null);
    public static readonly DependencyProperty InternetIntervalProperty = Register(nameof(InternetInterval), typeof(TimeSpan?), null);
    public static readonly DependencyProperty EmptyTextProperty = Register(nameof(EmptyText), typeof(string), "Press Start to begin monitoring");

    // 6.5-m3 (Pulsator timeline): explicit range (Live / frozen / panned), metric, events, quiet lifeline mode.
    public static readonly DependencyProperty RangeStartProperty = Register(nameof(RangeStart), typeof(TimeSpan?), null);
    public static readonly DependencyProperty RangeEndProperty = Register(nameof(RangeEnd), typeof(TimeSpan?), null);
    public static readonly DependencyProperty MetricProperty = Register(nameof(Metric), typeof(ChartMetric), ChartMetric.Latency);
    public static readonly DependencyProperty EventsProperty = Register(nameof(Events), typeof(ChartEventLog), null);
    public static readonly DependencyProperty LifelineProperty = Register(nameof(Lifeline), typeof(bool), false);

    // 6.5-m3.1: readable scale (robust Auto / Full range), series names and local time for hover details.
    public static readonly DependencyProperty FullScaleProperty = Register(nameof(FullScale), typeof(bool), false);
    public static readonly DependencyProperty GatewayLabelProperty = Register(nameof(GatewayLabel), typeof(string), "Gateway");
    public static readonly DependencyProperty InternetLabelProperty = Register(nameof(InternetLabel), typeof(string), "Internet");
    public static readonly DependencyProperty DnsLabelProperty = Register(nameof(DnsLabel), typeof(string), "DNS");
    public static readonly DependencyProperty TimeFormatterProperty = Register(nameof(TimeFormatter), typeof(Func<TimeSpan, string>), null);
    public static readonly DependencyProperty HiddenTextProperty = Register(nameof(HiddenText), typeof(string), "All series are hidden — tick a probe to show it");

    /// <summary>False (default): robust Auto scale, a rare spike is clipped and flagged. True: the scale holds the highest value.</summary>
    public bool FullScale { get => (bool)GetValue(FullScaleProperty); set => SetValue(FullScaleProperty, value); }

    public string GatewayLabel { get => (string)GetValue(GatewayLabelProperty); set => SetValue(GatewayLabelProperty, value); }

    public string InternetLabel { get => (string)GetValue(InternetLabelProperty); set => SetValue(InternetLabelProperty, value); }

    public string DnsLabel { get => (string)GetValue(DnsLabelProperty); set => SetValue(DnsLabelProperty, value); }

    public Func<TimeSpan, string>? TimeFormatter { get => (Func<TimeSpan, string>?)GetValue(TimeFormatterProperty); set => SetValue(TimeFormatterProperty, value); }

    public string HiddenText { get => (string)GetValue(HiddenTextProperty); set => SetValue(HiddenTextProperty, value); }

    /// <summary>m3.1: tooltip when the pointer is not on a mark (the chart's own tooltip shows mark details).</summary>
    public static readonly DependencyProperty HintProperty = DependencyProperty.Register(nameof(Hint), typeof(string), typeof(LatencyChart),
        new PropertyMetadata(null, (d, e) =>
        {
            var tip = ((LatencyChart)d)._tip;
            if (tip.Content is null || Equals(tip.Content, e.OldValue))
            {
                tip.Content = e.NewValue;
            }
        }));

    public string? Hint { get => (string?)GetValue(HintProperty); set => SetValue(HintProperty, value); }

    private readonly ScaleSmoother _smoother = new();
    private readonly List<(Rect Area, string Text)> _hits = []; // hover details of the last drawing
    private readonly ToolTip _tip = new() { Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse };

    public TimeSpan? RangeStart { get => (TimeSpan?)GetValue(RangeStartProperty); set => SetValue(RangeStartProperty, value); }

    public TimeSpan? RangeEnd { get => (TimeSpan?)GetValue(RangeEndProperty); set => SetValue(RangeEndProperty, value); }

    public ChartMetric Metric { get => (ChartMetric)GetValue(MetricProperty); set => SetValue(MetricProperty, value); }

    public ChartEventLog? Events { get => (ChartEventLog?)GetValue(EventsProperty); set => SetValue(EventsProperty, value); }

    /// <summary>Thin quiet lifeline (Simple view): no axes, labels or hint; same measured series, gaps and failure marks.</summary>
    public bool Lifeline { get => (bool)GetValue(LifelineProperty); set => SetValue(LifelineProperty, value); }

    private (TimeSpan, TimeSpan, long, long, long, long, double, double, int, ChartMetric)? _drawn; // nothing changed: no redraw

    public Brush? GatewayBrush { get => (Brush?)GetValue(GatewayBrushProperty); set => SetValue(GatewayBrushProperty, value); }

    public Brush? InternetBrush { get => (Brush?)GetValue(InternetBrushProperty); set => SetValue(InternetBrushProperty, value); }

    public Brush? DnsBrush { get => (Brush?)GetValue(DnsBrushProperty); set => SetValue(DnsBrushProperty, value); }

    public TimeSpan? GatewayInterval { get => (TimeSpan?)GetValue(GatewayIntervalProperty); set => SetValue(GatewayIntervalProperty, value); }

    public TimeSpan? InternetInterval { get => (TimeSpan?)GetValue(InternetIntervalProperty); set => SetValue(InternetIntervalProperty, value); }

    public string EmptyText { get => (string)GetValue(EmptyTextProperty); set => SetValue(EmptyTextProperty, value); }

    private readonly DrawingVisual _visual = new();
    private readonly Typeface _typeface = new("Segoe UI");
    private Pen _gridPen = null!;
    private Pen _contextPen = null!;
    private int _penVersion = -1;

    public LatencyChart()
    {
        AddVisualChild(_visual);
        IsVisibleChanged += (_, _) => Redraw();
        SizeChanged += (_, _) =>
        {
            _drawn = null;
            Redraw();
        };
        Loaded += (_, _) =>
        {
            Palette.Changed += OnThemeChanged; // r5.3: redraw in the new theme (subscribed only while loaded)
            Redraw();
        };
        Unloaded += (_, _) => Palette.Changed -= OnThemeChanged;

        // m3.1: hover / focus details (failed attempts with counts, events, clipped peaks) from the last drawing.
        ToolTipService.SetInitialShowDelay(this, 150);
        ToolTipService.SetShowDuration(this, 60_000);
        ToolTip = _tip;
        MouseMove += (_, e) => ShowHit(e.GetPosition(this));
        MouseLeave += (_, _) => _tip.Content = Hint;
        ToolTipOpening += (_, e) =>
        {
            if (_tip.Content is null)
            {
                e.Handled = true;
            }
        };
    }

    private void ShowHit(Point at)
    {
        var texts = _hits.Where(h => h.Area.Contains(at)).Select(h => h.Text).Distinct().ToArray();
        var content = texts.Length == 0 ? Hint : string.Join("\n", texts.Take(6)) + (texts.Length > 6 ? $"\n+{texts.Length - 6} more" : string.Empty);
        if (!Equals(_tip.Content, content))
        {
            _tip.Content = content;
            if (content is null)
            {
                _tip.IsOpen = false;
            }
        }
    }

    private string When(TimeSpan time) => TimeFormatter?.Invoke(time) ?? Label(time);

    public ChartSeries? Gateway { get => (ChartSeries?)GetValue(GatewayProperty); set => SetValue(GatewayProperty, value); }

    public ChartSeries? Internet { get => (ChartSeries?)GetValue(InternetProperty); set => SetValue(InternetProperty, value); }

    public ChartSeries? Dns { get => (ChartSeries?)GetValue(DnsProperty); set => SetValue(DnsProperty, value); }

    public TimeSpan Now { get => (TimeSpan)GetValue(NowProperty); set => SetValue(NowProperty, value); }

    public TimeSpan History { get => (TimeSpan)GetValue(HistoryProperty); set => SetValue(HistoryProperty, value); }

    public TimeSpan IcmpInterval { get => (TimeSpan)GetValue(IcmpIntervalProperty); set => SetValue(IcmpIntervalProperty, value); }

    public TimeSpan DnsInterval { get => (TimeSpan)GetValue(DnsIntervalProperty); set => SetValue(DnsIntervalProperty, value); }

    public bool ShowGateway { get => (bool)GetValue(ShowGatewayProperty); set => SetValue(ShowGatewayProperty, value); }

    public bool ShowInternet { get => (bool)GetValue(ShowInternetProperty); set => SetValue(ShowInternetProperty, value); }

    public bool ShowDns { get => (bool)GetValue(ShowDnsProperty); set => SetValue(ShowDnsProperty, value); }

    protected override int VisualChildrenCount => 1;

    protected override Visual GetVisualChild(int index) =>
        index == 0 ? _visual : throw new ArgumentOutOfRangeException(nameof(index));

    // Time properties (Now, range) redraw only when the drawn range really changes; every other property (series,
    // brushes, toggles, cadences, metric, mode) forces a redraw.
    private static DependencyProperty Register(string name, Type type, object? defaultValue) =>
        DependencyProperty.Register(name, type, typeof(LatencyChart),
            new PropertyMetadata(defaultValue, (d, e) =>
            {
                var chart = (LatencyChart)d;
                if (e.Property.Name is not (nameof(Now) or nameof(RangeStart) or nameof(RangeEnd)))
                {
                    chart._drawn = null;
                    chart._smoother.Reset(); // m3.1: other series / metric / mode → the scale fits the visible series again
                }

                chart.Redraw();
            }));

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        _drawn = null;
        Redraw();
    }

    /// <summary>Pens in the active theme (rebuilt only when the theme changes).</summary>
    private void EnsurePens()
    {
        if (_penVersion == Palette.Version)
        {
            return;
        }

        _penVersion = Palette.Version;
        _gridPen = new Pen(Palette.Secondary, 1);
        _gridPen.Freeze();
        _contextPen = new Pen(Palette.Border, 1) { DashStyle = DashStyles.Dash };
        _contextPen.Freeze();
    }

    private void Redraw()
    {
        EnsurePens();
        var width = ActualWidth;
        var height = ActualHeight;
        if (!IsVisible)
        {
            _drawn = null; // m3: a hidden chart (other mode, hidden zone) does no work; it redraws when shown
            return;
        }

        var (rangeStart, rangeEnd) = RangeEnd is { } explicitEnd ? (RangeStart ?? explicitEnd - History, explicitEnd) : (Now - History, Now);

        // m3: bounded work — a frozen range with unchanged data, size, theme and metric is not redrawn on every tick.
        var key = (rangeStart, rangeEnd, Gateway?.Version ?? -1, Internet?.Version ?? -1, Dns?.Version ?? -1, Events?.Version ?? -1, width, height, Palette.Version, Metric);
        if (_drawn == key)
        {
            return;
        }

        _drawn = key;
        using var dc = _visual.RenderOpen();
        if (width < LeftMargin + RightMargin + 20 || height < TopMargin + BottomMargin + 20)
        {
            return;
        }

        var plot = new Rect(LeftMargin, TopMargin, width - LeftMargin - RightMargin, height - TopMargin - BottomMargin);
        var columns = Math.Max(1, (int)plot.Width);
        var end = rangeEnd;
        var start = rangeStart;
        var span = end - start;
        var dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        var series = new List<(DecimatedSeries Data, Brush Brush, string Name)>();
        Add(series, ShowGateway, Gateway, GatewayBrush ?? Palette.Cyan, GatewayLabel, GatewayInterval ?? IcmpInterval, start, end, columns, Metric);
        Add(series, ShowInternet, Internet, InternetBrush ?? Palette.Green, InternetLabel, InternetInterval ?? IcmpInterval, start, end, columns, Metric);
        Add(series, ShowDns, Dns, DnsBrush ?? Palette.Purple, DnsLabel, DnsInterval, start, end, columns, Metric);
        _hits.Clear();

        // m3.1: loss is always 0–100 %; latency / jitter use a robust ceiling of the visible series (a rare spike is clipped
        // and flagged with its real value) unless Full range is chosen; the highest value is never altered, only clipped.
        var highest = series.Count == 0 ? 0 : series.Max(s => s.Data.MaximumMs);
        var scale = Metric == ChartMetric.Loss
            ? new ChartScale(100, [0, 25, 50, 75, 100])
            : FullScale
                ? ChartScale.For(highest)
                : ChartScale.For(Math.Min(highest, _smoother.Next(ChartScale.For(ChartScalePolicy.RobustCeiling(
                    series.SelectMany(s => s.Data.Columns.Select(c => c.Maximum)).ToArray())).MaximumMs, Now)));
        string Tick(double value) => Metric == ChartMetric.Loss ? value.ToString("0", CultureInfo.InvariantCulture) + " %" : ChartScale.Label(value);

        // Background and horizontal grid with labels (milliseconds, or % for loss). The lifeline is quiet: no axes.
        dc.DrawRectangle(Lifeline ? Brushes.Transparent : Palette.Panel, null, new Rect(0, 0, width, height));
        if (!Lifeline)
        {
            foreach (var tick in scale.Ticks)
            {
                var y = Y(tick, scale, plot);
                dc.DrawLine(_gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
                DrawText(dc, Tick(tick), new Point(4, y - 7), Palette.TextSecondary, 10, dip);
            }

            // Time labels relative to the end of the range ("now" only when it is now).
            var live = RangeEnd is null || RangeEnd >= Now - TimeSpan.FromMilliseconds(500);
            DrawText(dc, "-" + Label(span), new Point(plot.Left, plot.Bottom + 3), Palette.TextSecondary, 10, dip);
            DrawText(dc, "-" + Label(span / 2), new Point(plot.Left + (plot.Width / 2) - 12, plot.Bottom + 3), Palette.TextSecondary, 10, dip);
            DrawText(dc, live ? "now" : "end", new Point(plot.Right - 22, plot.Bottom + 3), Palette.TextSecondary, 10, dip);
        }

        if (series.All(s => s.Data.Columns.Count == 0 && s.Data.Markers.Count == 0))
        {
            if (!Lifeline)
            {
                var hidden = !ShowGateway && !ShowInternet && !ShowDns;
                DrawText(dc, hidden ? HiddenText : Now == TimeSpan.Zero ? EmptyText : "No data in this range",
                    new Point(plot.Left + (plot.Width / 2) - 80, plot.Top + (plot.Height / 2) - 8), Palette.TextSecondary, 12, dip);
            }

            DrawEvents(dc, start, end, plot);
            return;
        }

        dc.PushClip(new RectangleGeometry(new Rect(plot.Left - 1, plot.Top - 1, plot.Width + 2, plot.Height + 2)));
        foreach (var (data, brush, name) in series)
        {
            DrawSeries(dc, data, brush, name, scale, plot, start, end);
        }

        DrawEvents(dc, start, end, plot);
        dc.Pop();
        if (!Lifeline && !FullScale && Metric != ChartMetric.Loss && highest > scale.MaximumMs)
        {
            DrawText(dc, "▲ " + ChartScale.Label(highest) + " clipped", new Point(plot.Right - 92, plot.Top + 1), Palette.TextSecondary, 9.5, dip);
        }
    }

    private TimeSpan ColumnTime(int x, TimeSpan start, TimeSpan end, Rect plot) =>
        start + TimeSpan.FromTicks((long)((end - start).Ticks * ((x + 0.5) / Math.Max(1, plot.Width))));

    /// <summary>m3: event ticks at the top — amber context change, gray user action / sleep, red failure, green recovery.</summary>
    private void DrawEvents(DrawingContext dc, TimeSpan start, TimeSpan end, Rect plot)
    {
        if (Events is not { } log || Lifeline || end <= start)
        {
            return;
        }

        // m3.1: events closer than 4 px share one mark (the most serious colour, larger when grouped); hover lists them.
        var groups = new List<List<ChartEvent>>();
        double lastX = double.NegativeInfinity;
        foreach (var item in log.Between(start, end).OrderBy(e => e.Time))
        {
            var x = plot.Left + ((item.Time - start).Ticks * plot.Width / (end - start).Ticks);
            if (x - lastX < 4 && groups.Count > 0)
            {
                groups[^1].Add(item);
            }
            else
            {
                groups.Add([item]);
                lastX = x;
            }
        }

        foreach (var group in groups)
        {
            var x = plot.Left + ((group[0].Time - start).Ticks * plot.Width / (end - start).Ticks);
            var worst = group.OrderByDescending(Severity).First();
            var brush = EventBrush(worst.Kind);
            var radius = group.Count > 1 ? 3.5 : 2.5;
            dc.DrawRectangle(brush, null, new Rect(x - 1, plot.Top - 2, 2, 9));
            dc.DrawEllipse(brush, null, new Point(x, plot.Top - 3), radius, radius);
            foreach (var item in group)
            {
                _hits.Add((new Rect(x - 6, plot.Top - 8, 12, 18), $"{When(item.Time)} · {item.Describe()}"));
            }
        }

        static int Severity(ChartEvent e) => e.IsProblem ? 3 : e.Kind is ChartEventKind.ConfigChange or ChartEventKind.WifiChange or ChartEventKind.ContextChange ? 2 : e.IsNeutral ? 0 : 1;
    }

    private static Brush EventBrush(ChartEventKind kind) => kind switch
    {
        ChartEventKind.ContextChange or ChartEventKind.ConfigChange or ChartEventKind.WifiChange => Palette.Warning,
        ChartEventKind.Failure or ChartEventKind.LinkDown or ChartEventKind.AdapterGone or ChartEventKind.WifiDisconnected => Palette.Error,
        ChartEventKind.Recovery or ChartEventKind.LinkUp or ChartEventKind.AdapterBack or ChartEventKind.WifiConnected => Palette.Green,
        _ => Palette.Stale,
    };

    private static void Add(List<(DecimatedSeries, Brush, string)> target, bool visible, ChartSeries? source, Brush brush, string name, TimeSpan interval, TimeSpan start, TimeSpan end, int columns, ChartMetric metric)
    {
        if (!visible || source is null)
        {
            return;
        }

        // A gap longer than 2.5 sampling intervals is missing data: the line is broken there.
        var maximumGap = TimeSpan.FromTicks((long)(interval.Ticks * 2.5)) + TimeSpan.FromMilliseconds(50);
        if (metric == ChartMetric.Latency)
        {
            target.Add((ChartDecimator.Decimate(source.Since(start), start, end, columns, maximumGap), brush, name));
            return;
        }

        // m3: jitter / loss derived from the measured points of the range (loss needs its 10 s window before it); the
        // failure marks of the measured points stay visible.
        var points = source.Since(start - ChartMetrics.LossWindow);
        var derived = ChartDecimator.Decimate(ChartMetrics.Derive(points, metric, maximumGap), start, end, columns, maximumGap);
        var marks = ChartDecimator.Decimate(points, start, end, columns, maximumGap).Markers;
        target.Add((derived with { Markers = marks }, brush, name));
    }

    private void DrawSeries(DrawingContext dc, DecimatedSeries data, Brush brush, string name, ChartScale scale, Rect plot, TimeSpan start, TimeSpan end)
    {
        var pen = new Pen(brush, Lifeline ? 1.2 : 1.6) { LineJoin = PenLineJoin.Round };
        pen.Freeze();

        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            ChartColumn? previous = null;
            foreach (var column in data.Columns)
            {
                var x = plot.Left + column.X + 0.5;
                if (column.ConnectToPrevious && previous is { } p)
                {
                    g.BeginFigure(new Point(plot.Left + p.X + 0.5, Y(p.Exit, scale, plot)), false, false);
                    g.LineTo(new Point(x, Y(column.Entry, scale, plot)), true, false);
                }

                if (column.Maximum > column.Minimum)
                {
                    g.BeginFigure(new Point(x, Y(column.Minimum, scale, plot)), false, false);
                    g.LineTo(new Point(x, Y(column.Maximum, scale, plot)), true, false);
                }
                else if (!column.ConnectToPrevious)
                {
                    // Isolated sample: a short tick so it stays visible.
                    g.BeginFigure(new Point(x - 1, Y(column.Minimum, scale, plot)), false, false);
                    g.LineTo(new Point(x + 1, Y(column.Minimum, scale, plot)), true, false);
                }

                previous = column;
            }
        }

        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);

        // m3.1: clipped values (beyond the readable scale) — a small up-arrow in the series colour, real peak on hover.
        var unit = Metric == ChartMetric.Loss ? " %" : " ms";
        foreach (var column in data.Columns.Where(c => c.Maximum > scale.MaximumMs))
        {
            var x = plot.Left + column.X + 0.5;
            var arrow = new StreamGeometry();
            using (var g = arrow.Open())
            {
                g.BeginFigure(new Point(x, plot.Top), true, true);
                g.LineTo(new Point(x - 3, plot.Top + 4), true, false);
                g.LineTo(new Point(x + 3, plot.Top + 4), true, false);
            }

            arrow.Freeze();
            dc.DrawGeometry(brush, null, arrow);
            _hits.Add((new Rect(x - 4, plot.Top - 2, 8, 10),
                $"{name} · {When(ColumnTime(column.X, start, end, plot))} · peak {column.Maximum.ToString("0.#", CultureInfo.InvariantCulture)}{unit} (beyond the scale)"));
        }

        foreach (var marker in data.Markers)
        {
            if (Lifeline && marker.Kind != ChartMarkerKind.Loss)
            {
                continue; // quiet lifeline: only measured failures are marked
            }

            var x = plot.Left + marker.X + 0.5;
            var count = marker.Count > 1 ? $" ×{marker.Count}" : string.Empty;
            var at = When(ColumnTime(marker.X, start, end, plot));
            var what = marker.Kind switch
            {
                ChartMarkerKind.Loss => $"{name} · {at} · failed attempt{count} (no answer)",
                ChartMarkerKind.ResponseError => $"{name} · {at} · error answer{count}",
                ChartMarkerKind.LocalError => $"{name} · {at} · local error{count} (not counted as loss)",
                _ => $"{name} · {at} · new context (interface / target changed)",
            };
            _hits.Add((new Rect(x - 3, plot.Top - 2, 6, plot.Height + 4), what));
            if (marker.Count > 1 && marker.Kind == ChartMarkerKind.Loss && !Lifeline)
            {
                dc.DrawRectangle(Palette.Error, null, new Rect(x - 2, plot.Top, 4, 9)); // grouped failures: a wider mark
            }

            switch (marker.Kind)
            {
                case ChartMarkerKind.Loss:
                    dc.DrawRectangle(Palette.Error, null, new Rect(x - 1, plot.Top, 2, 7));
                    break;
                case ChartMarkerKind.ResponseError:
                    dc.DrawRectangle(Palette.Warning, null, new Rect(x - 1, plot.Top + 8, 2, 5));
                    break;
                case ChartMarkerKind.LocalError:
                    dc.DrawRectangle(Palette.Warning, null, new Rect(x - 1, plot.Bottom - 7, 2, 7));
                    break;
                case ChartMarkerKind.ContextStart:
                    dc.DrawLine(_contextPen, new Point(x, plot.Top), new Point(x, plot.Bottom));
                    break;
            }
        }
    }

    private static double Y(double ms, ChartScale scale, Rect plot) =>
        plot.Bottom - (Math.Min(ms, scale.MaximumMs) / scale.MaximumMs * plot.Height);

    private void DrawText(DrawingContext dc, string text, Point origin, Brush brush, double size, double dip)
    {
        var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, size, brush, dip);
        dc.DrawText(formatted, origin);
    }

    private static string Label(TimeSpan span) => span.TotalSeconds < 60
        ? $"{span.TotalSeconds:0} s"
        : span.TotalMinutes < 60 ? $"{span.TotalMinutes:0.#} min" : $"{span.TotalHours:0.#} h";
}
