using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace EvaPulse.App.Controls;

/// <summary>
/// r5.2 — places its children evenly on a circle around the centre (the Probe Launcher constellation); the first child
/// starts at the top and children keep their own size. r5.2.1 — with <see cref="Rotates"/> the whole constellation turns
/// slowly: <b>one</b> animation of this panel's <see cref="Angle"/> (no timer, nothing per satellite), decorative only
/// (it says nothing about dispatches, health or pause). Children are moved, never rotated, so their labels stay upright.
/// It runs only while the panel is loaded and visible and Windows animations are on; otherwise the constellation stands
/// still. <see cref="SlotWidth"/> is the room each child has along the circle (labels bind their width to it).
/// </summary>
public sealed class OrbitPanel : Panel
{
    public static readonly DependencyProperty AngleProperty = DependencyProperty.Register(
        nameof(Angle), typeof(double), typeof(OrbitPanel), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsArrange));

    public static readonly DependencyProperty RotatesProperty = DependencyProperty.Register(
        nameof(Rotates), typeof(bool), typeof(OrbitPanel), new PropertyMetadata(false, (d, _) => ((OrbitPanel)d).SyncRotation()));

    public static readonly DependencyProperty SecondsPerTurnProperty = DependencyProperty.Register(
        nameof(SecondsPerTurn), typeof(double), typeof(OrbitPanel), new PropertyMetadata(180.0));

    private static readonly DependencyPropertyKey SlotWidthKey = DependencyProperty.RegisterReadOnly(
        nameof(SlotWidth), typeof(double), typeof(OrbitPanel), new PropertyMetadata(64.0));

    public static readonly DependencyProperty SlotWidthProperty = SlotWidthKey.DependencyProperty;

    private bool _running;

    public OrbitPanel()
    {
        Loaded += (_, _) =>
        {
            Palette.Changed += OnThemeChanged; // r5.3: the theme's motion intensity
            SyncRotation();
        };
        Unloaded += (_, _) =>
        {
            Palette.Changed -= OnThemeChanged;
            SyncRotation();
        };
        IsVisibleChanged += (_, _) => SyncRotation();
    }

    /// <summary>Offset of the constellation in degrees (animated when rotating).</summary>
    public double Angle
    {
        get => (double)GetValue(AngleProperty);
        set => SetValue(AngleProperty, value);
    }

    /// <summary>Slow decorative rotation (still when hidden, unloaded or with Windows animations off).</summary>
    public bool Rotates
    {
        get => (bool)GetValue(RotatesProperty);
        set => SetValue(RotatesProperty, value);
    }

    /// <summary>Duration of one turn.</summary>
    public double SecondsPerTurn
    {
        get => (double)GetValue(SecondsPerTurnProperty);
        set => SetValue(SecondsPerTurnProperty, value);
    }

    /// <summary>Width available to each child along the circle (labels trim to it; the full target is in the tooltip).</summary>
    public double SlotWidth => (double)GetValue(SlotWidthProperty);

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 220 : availableSize.Width;
        var height = double.IsInfinity(availableSize.Height) ? Math.Min(width, 220) : availableSize.Height;
        var count = Math.Max(1, InternalChildren.Count);
        var roughRadius = Math.Max(10, (Math.Min(width, height) / 2) - 24);
        var slot = Math.Clamp((2 * Math.PI * roughRadius / count) - 6, 30, 96);
        if (Math.Abs(slot - SlotWidth) > 0.5)
        {
            SetValue(SlotWidthKey, slot);
        }

        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }

        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var count = InternalChildren.Count;
        var center = new Point(finalSize.Width / 2, finalSize.Height / 2);
        double halfWidth = 0, halfHeight = 0;
        foreach (UIElement child in InternalChildren)
        {
            halfWidth = Math.Max(halfWidth, child.DesiredSize.Width / 2);
            halfHeight = Math.Max(halfHeight, child.DesiredSize.Height / 2);
        }

        // An ellipse that keeps every child inside the panel at any angle (no clipping while turning).
        var radiusX = Math.Max(0, (finalSize.Width / 2) - halfWidth - 2);
        var radiusY = Math.Max(0, (finalSize.Height / 2) - halfHeight - 2);
        for (var i = 0; i < count; i++)
        {
            var child = InternalChildren[i];
            var angle = (-90 + Angle + (360.0 * i / Math.Max(1, count))) * Math.PI / 180;
            var x = center.X + (radiusX * Math.Cos(angle)) - (child.DesiredSize.Width / 2);
            var y = center.Y + (radiusY * Math.Sin(angle)) - (child.DesiredSize.Height / 2);
            child.Arrange(new Rect(new Point(x, y), child.DesiredSize));
        }

        return finalSize;
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_running)
        {
            Rotates = false; // restart at the new theme's pace
            Rotates = true;
        }
        else
        {
            SyncRotation();
        }
    }

    /// <summary>The active theme's motion intensity (0 = still … 1).</summary>
    private double Motion => TryFindResource("Motion.Intensity") is double m ? Math.Clamp(m, 0, 1) : 1;

    private void SyncRotation()
    {
        var run = Rotates && IsLoaded && IsVisible && EmissionHalo.AnimationsEnabled && Motion > 0;
        if (run == _running)
        {
            return;
        }

        _running = run;
        var from = Angle % 360;
        if (run)
        {
            var turn = new DoubleAnimation(from, from + 360, TimeSpan.FromSeconds(Math.Max(10, SecondsPerTurn) / Math.Max(0.25, Motion)))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            };
            Timeline.SetDesiredFrameRate(turn, 20); // slow motion: a low frame rate is enough
            turn.Freeze();
            BeginAnimation(AngleProperty, turn);
        }
        else
        {
            BeginAnimation(AngleProperty, null); // stops; the constellation stays where it was
            Angle = from;
        }
    }
}
