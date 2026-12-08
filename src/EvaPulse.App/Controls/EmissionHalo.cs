using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace EvaPulse.App.Controls;

/// <summary>
/// Phase 6.4.1 constellation: a soft cyan halo behind a stream's satellite icon that pulses once (~160 ms) each time the
/// bound <see cref="Emissions"/> counter increases — i.e. once per refresh in which Pulse Core really dispatched for
/// that stream. Never driven by a timer of its own; changes before the control is loaded are ignored (no replay when a
/// window opens). With Windows animations off or software rendering, it shows a static cue instead
/// (<see cref="IsRecentlyActive"/>). One frozen brush shared by every halo; no effects.
/// </summary>
public sealed class EmissionHalo : FrameworkElement
{
    private static Brush? _haloBrush;
    private static int _haloVersion = -1;

    /// <summary>r5.3: the halo in the active theme's accent (rebuilt only when the theme changes).</summary>
    private static Brush HaloBrush
    {
        get
        {
            if (_haloBrush is null || _haloVersion != Palette.Version)
            {
                _haloBrush = CreateBrush();
                _haloVersion = Palette.Version;
            }

            return _haloBrush;
        }
    }
    private static readonly Duration PulseDuration = new(TimeSpan.FromMilliseconds(160));

    public static readonly DependencyProperty EmissionsProperty = DependencyProperty.Register(
        nameof(Emissions), typeof(long), typeof(EmissionHalo), new PropertyMetadata(0L, OnEmissionsChanged));

    public static readonly DependencyProperty IsRecentlyActiveProperty = DependencyProperty.Register(
        nameof(IsRecentlyActive), typeof(bool), typeof(EmissionHalo), new PropertyMetadata(false, OnRecentChanged));

    public EmissionHalo()
    {
        IsHitTestVisible = false;
        Opacity = 0;
        Unloaded += (_, _) => BeginAnimation(OpacityProperty, null); // nothing keeps running after close
    }

    public long Emissions
    {
        get => (long)GetValue(EmissionsProperty);
        set => SetValue(EmissionsProperty, value);
    }

    public bool IsRecentlyActive
    {
        get => (bool)GetValue(IsRecentlyActiveProperty);
        set => SetValue(IsRecentlyActiveProperty, value);
    }

    /// <summary>Windows client-area animations on and hardware rendering available.</summary>
    internal static bool AnimationsEnabled =>
        SystemParameters.ClientAreaAnimation && (RenderCapability.Tier >> 16) > 0;

    protected override void OnRender(DrawingContext drawingContext)
    {
        var radius = Math.Min(ActualWidth, ActualHeight) / 2;
        if (radius > 0)
        {
            drawingContext.DrawEllipse(HaloBrush, null, new Point(ActualWidth / 2, ActualHeight / 2), radius, radius);
        }
    }

    private static void OnEmissionsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var halo = (EmissionHalo)d;
        if (!halo.IsLoaded || (long)e.NewValue <= (long)e.OldValue)
        {
            return; // first binding / reopened window: current state only, never a replay
        }

        if (AnimationsEnabled)
        {
            var pulse = new DoubleAnimation(0.9, 0, PulseDuration) { FillBehavior = FillBehavior.Stop };
            halo.BeginAnimation(OpacityProperty, pulse, HandoffBehavior.SnapshotAndReplace); // restart, no backlog
        }
        else
        {
            halo.Opacity = halo.IsRecentlyActive ? 0.55 : 0;
        }
    }

    private static void OnRecentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var halo = (EmissionHalo)d;
        if (!AnimationsEnabled)
        {
            halo.Opacity = (bool)e.NewValue ? 0.55 : 0; // static activity cue
        }
    }

    private static Brush CreateBrush()
    {
        var accent = Palette.AccentColor;
        var brush = new RadialGradientBrush(Color.FromArgb(0xB0, accent.R, accent.G, accent.B), Color.FromArgb(0x00, accent.R, accent.G, accent.B));
        brush.Freeze();
        return brush;
    }
}
