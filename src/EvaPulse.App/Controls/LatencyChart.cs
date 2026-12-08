using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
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
    private const double LeftMargin = 52;
    private const double RightMargin = 10;
    private const double TopMargin = 10;
    private const double BottomMargin = 20;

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
        SizeChanged += (_, _) => Redraw();
        Loaded += (_, _) =>
        {
            Palette.Changed += OnThemeChanged; // r5.3: redraw in the new theme (subscribed only while loaded)
            Redraw();
        };
        Unloaded += (_, _) => Palette.Changed -= OnThemeChanged;
    }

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

    private static DependencyProperty Register(string name, Type type, object? defaultValue) =>
        DependencyProperty.Register(name, type, typeof(LatencyChart),
            new PropertyMetadata(defaultValue, (d, _) => ((LatencyChart)d).Redraw()));

    private void OnThemeChanged(object? sender, EventArgs e) => Redraw();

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
        using var dc = _visual.RenderOpen();
        if (width < LeftMargin + RightMargin + 20 || height < TopMargin + BottomMargin + 20)
        {
            return;
        }

        var plot = new Rect(LeftMargin, TopMargin, width - LeftMargin - RightMargin, height - TopMargin - BottomMargin);
        var columns = Math.Max(1, (int)plot.Width);
        var end = Now;
        var start = end - History;
        var dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        var series = new List<(DecimatedSeries Data, Brush Brush)>();
        Add(series, ShowGateway, Gateway, GatewayBrush ?? Palette.Cyan, GatewayInterval ?? IcmpInterval, start, end, columns);
        Add(series, ShowInternet, Internet, InternetBrush ?? Palette.Green, InternetInterval ?? IcmpInterval, start, end, columns);
        Add(series, ShowDns, Dns, DnsBrush ?? Palette.Purple, DnsInterval, start, end, columns);

        var scale = ChartScale.For(series.Count == 0 ? 0 : series.Max(s => s.Data.MaximumMs));

        // Background and horizontal grid with labels (milliseconds).
        dc.DrawRectangle(Palette.Panel, null, new Rect(0, 0, width, height));
        foreach (var tick in scale.Ticks)
        {
            var y = Y(tick, scale, plot);
            dc.DrawLine(_gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            DrawText(dc, ChartScale.Label(tick), new Point(4, y - 7), Palette.TextSecondary, 10, dip);
        }

        // Time labels: -history ... now.
        DrawText(dc, "-" + Label(History), new Point(plot.Left, plot.Bottom + 3), Palette.TextSecondary, 10, dip);
        DrawText(dc, "-" + Label(History / 2), new Point(plot.Left + (plot.Width / 2) - 12, plot.Bottom + 3), Palette.TextSecondary, 10, dip);
        DrawText(dc, "now", new Point(plot.Right - 22, plot.Bottom + 3), Palette.TextSecondary, 10, dip);

        if (series.All(s => s.Data.Columns.Count == 0 && s.Data.Markers.Count == 0))
        {
            DrawText(dc, Now == TimeSpan.Zero ? EmptyText : "Waiting for data…",
                new Point(plot.Left + (plot.Width / 2) - 80, plot.Top + (plot.Height / 2) - 8), Palette.TextSecondary, 12, dip);
            return;
        }

        dc.PushClip(new RectangleGeometry(new Rect(plot.Left - 1, plot.Top - 1, plot.Width + 2, plot.Height + 2)));
        foreach (var (data, brush) in series)
        {
            DrawSeries(dc, data, brush, scale, plot);
        }

        dc.Pop();
    }

    private static void Add(List<(DecimatedSeries, Brush)> target, bool visible, ChartSeries? source, Brush brush, TimeSpan interval, TimeSpan start, TimeSpan end, int columns)
    {
        if (!visible || source is null)
        {
            return;
        }

        // A gap longer than 2.5 sampling intervals is missing data: the line is broken there.
        var maximumGap = TimeSpan.FromTicks((long)(interval.Ticks * 2.5)) + TimeSpan.FromMilliseconds(50);
        target.Add((ChartDecimator.Decimate(source.Since(start), start, end, columns, maximumGap), brush));
    }

    private void DrawSeries(DrawingContext dc, DecimatedSeries data, Brush brush, ChartScale scale, Rect plot)
    {
        var pen = new Pen(brush, 1.6) { LineJoin = PenLineJoin.Round };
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

        foreach (var marker in data.Markers)
        {
            var x = plot.Left + marker.X + 0.5;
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
        : $"{span.TotalMinutes:0.#} min";
}
