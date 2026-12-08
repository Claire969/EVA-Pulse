using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.App.Controls;

/// <summary>
/// Common part of the signal bar and gauge: a 0–100 signal quality, animated smoothly between samples,
/// coloured green / amber / red by signal level (not network health).
/// </summary>
public abstract class SignalVisual : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double?), typeof(SignalVisual), new PropertyMetadata(null, OnValueChanged));

    private static readonly Typeface Face = new("Segoe UI");

    /// <summary>
    /// Needle / bar movement toward the latest sample. Clock-driven (<see cref="CompositionTarget.Rendering"/>) instead of a WPF
    /// DoubleAnimation: identical samples never restart it, and it always ends exactly on the target.
    /// </summary>
    private readonly SignalTween _tween = new();
    private bool _rendering;
    private bool _placed;

    protected SignalVisual()
    {
        Loaded += (_, _) => EnsureFrames();
        Unloaded += (_, _) => StopFrames();
        IsVisibleChanged += (_, _) =>
        {
            // Hidden (other style, collapsed zone): no frames. Shown again: drawn directly on the latest sample.
            if (IsVisible)
            {
                _tween.Jump(Sample);
                InvalidateVisual();
            }
            else
            {
                StopFrames();
            }
        };
    }

    /// <summary>Signal quality 0–100, or null when unavailable.</summary>
    public double? Value { get => (double?)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }

    /// <summary>Position drawn now (needle angle, bar length). Converges to <see cref="Sample"/>.</summary>
    protected double DisplayValue => _tween.ValueAt(DateTimeOffset.UtcNow);

    /// <summary>Latest sample, clamped (0 when unavailable). The numeric percentage is drawn from this, never from the movement.</summary>
    protected double Sample => Math.Clamp(Value ?? 0, 0, 100);

    protected bool HasValue => Value.HasValue;

    /// <summary>Fixed signal segments (same thresholds as the view model), in the active theme's status colours.</summary>
    protected static (double From, double To, SolidColorBrush Brush)[] Segments =>
    [
        (0, AccessPointModuleViewModel.FairQuality, Palette.Error),
        (AccessPointModuleViewModel.FairQuality, AccessPointModuleViewModel.GoodQuality, Palette.Warning),
        (AccessPointModuleViewModel.GoodQuality, 100, Palette.Green),
    ];

    protected static Brush Dim(SolidColorBrush brush)
    {
        var dim = new SolidColorBrush(brush.Color) { Opacity = 0.25 };
        dim.Freeze();
        return dim;
    }

    /// <summary>Same thresholds as the view model: ≥ 70 green, 40–69 amber, &lt; 40 red.</summary>
    protected static Brush BrushFor(double quality) =>
        AccessPointModuleViewModel.LevelOf((int)Math.Round(quality)) switch
        {
            SignalLevel.Good => Palette.Green,
            SignalLevel.Fair => Palette.Warning,
            _ => Palette.Error,
        };

    protected FormattedText Text(string text, double size, Brush brush, FontWeight weight) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(Face.FontFamily, FontStyles.Normal, weight, FontStretches.Normal),
            size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var visual = (SignalVisual)d;
        if (!visual._placed || !visual.IsVisible)
        {
            // First sample, or not on screen: no movement to show.
            visual._tween.Jump(visual.Sample);
            visual._placed = true;
        }
        else if (visual._tween.Retarget(visual.Sample, DateTimeOffset.UtcNow))
        {
            visual.EnsureFrames();
        }

        visual.InvalidateVisual(); // new percentage, colour, and "—" when the value appears or disappears
    }

    private void EnsureFrames()
    {
        if (!_rendering && IsVisible && !_tween.IsSettled(DateTimeOffset.UtcNow))
        {
            CompositionTarget.Rendering += OnFrame;
            _rendering = true;
        }
    }

    private void StopFrames()
    {
        if (_rendering)
        {
            CompositionTarget.Rendering -= OnFrame;
            _rendering = false;
        }
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        InvalidateVisual();
        if (_tween.IsSettled(DateTimeOffset.UtcNow))
        {
            StopFrames(); // last frame drawn exactly on the target
        }
    }
}

/// <summary>
/// Compact horizontal signal bar with fixed threshold segments: red 0–39, amber 40–69, green 70–100.
/// The part up to the value is lit; the rest stays dim.
/// </summary>
public sealed class SignalBar : SignalVisual
{
    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 200 : Math.Min(availableSize.Width, 400), 12);

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = Math.Min(ActualHeight, 12);
        if (width < 10 || height < 4)
        {
            return;
        }

        var track = new Rect(0, (ActualHeight - height) / 2, width, height);
        dc.PushClip(new RectangleGeometry(track, height / 2, height / 2));
        var value = HasValue ? DisplayValue : 0; // read once per frame
        foreach (var (from, to, brush) in Segments)
        {
            var x0 = width * from / 100;
            var x1 = width * to / 100;
            dc.DrawRectangle(Dim(brush), null, new Rect(x0, track.Y, x1 - x0, height));
            var lit = Math.Min(to, value);
            if (lit > from)
            {
                dc.DrawRectangle(brush, null, new Rect(x0, track.Y, (width * lit / 100) - x0, height));
            }
        }

        dc.Pop();

        // Thin separators at the thresholds keep the segments readable.
        var mark = new Pen(Palette.Background, 1.5);
        mark.Freeze();
        foreach (var threshold in new[] { AccessPointModuleViewModel.FairQuality, AccessPointModuleViewModel.GoodQuality })
        {
            var x = width * threshold / 100.0;
            dc.DrawLine(mark, new Point(x, track.Top), new Point(x, track.Bottom));
        }
    }
}

/// <summary>Speedometer-style gauge (240° arc) for the same signal quality.</summary>
public sealed class SignalGauge : SignalVisual
{
    /// <summary>Second line under the percentage (RSSI, e.g. "-62 dBm").</summary>
    public static readonly DependencyProperty CaptionProperty = DependencyProperty.Register(
        nameof(Caption), typeof(string), typeof(SignalGauge),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public string? Caption { get => (string?)GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }

    private const double StartAngle = 150; // degrees, clockwise from +X (screen coordinates)
    private const double Sweep = 240;

    protected override Size MeasureOverride(Size availableSize)
    {
        // Never stretched to fill a tall zone: at most 220 px wide, height follows the width.
        var w = Math.Min(double.IsInfinity(availableSize.Width) ? 220 : availableSize.Width, 220);
        var h = double.IsInfinity(availableSize.Height) ? w * 0.9 : availableSize.Height;
        return new Size(w, Math.Min(h, Math.Max(90, w * 0.9)));
    }

    protected override void OnRender(DrawingContext dc)
    {
        const double pad = 6;
        var w = ActualWidth;
        var h = ActualHeight;
        var r = Math.Min((w / 2) - pad, (h - (2 * pad)) / 1.8);
        if (r < 25)
        {
            return;
        }

        var center = new Point(w / 2, pad + r);
        var thin = r * 0.09;
        var thick = r * 0.15;

        // Fixed, distinct segments: red < 40, amber 40–69, green ≥ 70 (signal only).
        foreach (var (from, to, segment) in Segments)
        {
            Arc(dc, center, r, from, to, segment, thin);
        }

        var labelSize = Math.Max(9, r * 0.13);
        foreach (var tick in new[] { 0, 50, 100 })
        {
            var p = PointAt(center, r - (thick * 1.7) - (labelSize * 0.8), tick);
            var label = Text(tick.ToString(CultureInfo.InvariantCulture), labelSize, Palette.TextSecondary, FontWeights.Normal);
            dc.DrawText(label, new Point(p.X - (label.Width / 2), p.Y - (label.Height / 2)));
        }

        string valueText;
        Brush valueBrush;
        if (HasValue)
        {
            // Needle and inner arc: moving toward the sample. Percentage and colour: the sample itself (same as the bar and the text).
            var shown = DisplayValue; // read once per frame so needle and arc agree
            var brush = BrushFor(Sample);
            if (shown > 0.5)
            {
                Arc(dc, center, r - (thick / 2) - (thin / 2) - 2, 0, shown, Dim((SolidColorBrush)brush), thick * 0.6);
            }

            var needle = new Pen(Palette.Text, Math.Max(2, r * 0.035)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            needle.Freeze();
            dc.DrawLine(needle, center, PointAt(center, r * 0.78, shown));
            dc.DrawEllipse(Palette.Text, null, center, r * 0.06, r * 0.06);
            valueText = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(Sample)} %");
            valueBrush = brush;
        }
        else
        {
            dc.DrawEllipse(Palette.Stale, null, center, r * 0.06, r * 0.06);
            valueText = "—";
            valueBrush = Palette.Stale;
        }

        var value = Text(valueText, Math.Max(12, r * 0.28), valueBrush, FontWeights.SemiBold);
        var valueTop = center.Y + (r * 0.14);
        dc.DrawText(value, new Point(center.X - (value.Width / 2), valueTop));
        if (!string.IsNullOrEmpty(Caption))
        {
            var caption = Text(Caption, Math.Max(10, r * 0.15), Palette.TextSecondary, FontWeights.Normal);
            dc.DrawText(caption, new Point(center.X - (caption.Width / 2), valueTop + value.Height - (r * 0.02)));
        }
    }

    private static Point PointAt(Point center, double radius, double value)
    {
        var angle = (StartAngle + (Sweep * Math.Clamp(value, 0, 100) / 100)) * Math.PI / 180;
        return new Point(center.X + (radius * Math.Cos(angle)), center.Y + (radius * Math.Sin(angle)));
    }

    private static void Arc(DrawingContext dc, Point center, double radius, double from, double to, Brush brush, double thickness)
    {
        if (to - from < 0.01)
        {
            return;
        }

        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(PointAt(center, radius, from), false, false);
            g.ArcTo(PointAt(center, radius, to), new Size(radius, radius), 0, Sweep * (to - from) / 100 > 180, SweepDirection.Clockwise, true, false);
        }

        geometry.Freeze();
        var pen = new Pen(brush, thickness) { StartLineCap = PenLineCap.Flat, EndLineCap = PenLineCap.Flat };
        pen.Freeze();
        dc.DrawGeometry(null, pen, geometry);
    }
}
