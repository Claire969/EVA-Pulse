using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using EvaPulse.Presentation.Pulsator;

namespace EvaPulse.App.Controls;

/// <summary>
/// 6.5-m3 — one shared, slow "breathing" phase for every visible health light (one timer for the whole application,
/// running only while at least one animated light is visible; none under reduced motion). Not a blink: a soft halo
/// that grows and fades over ~3.2 s.
/// </summary>
internal static class BreathingClock
{
    private const double PeriodSeconds = 3.2;
    private static readonly HashSet<HealthLight> Subscribers = [];
    private static DispatcherTimer? _timer;
    private static readonly DateTime Origin = DateTime.UtcNow;

    /// <summary>0…1…0 over the period (smooth).</summary>
    public static double Phase => (1 - Math.Cos((DateTime.UtcNow - Origin).TotalSeconds / PeriodSeconds * 2 * Math.PI)) / 2;

    public static void Subscribe(HealthLight light)
    {
        if (!Subscribers.Add(light))
        {
            return;
        }

        if (_timer is null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
            _timer.Tick += (_, _) =>
            {
                foreach (var subscriber in Subscribers)
                {
                    subscriber.InvalidateVisual();
                }
            };
        }

        _timer.Start();
    }

    public static void Unsubscribe(HealthLight light)
    {
        if (Subscribers.Remove(light) && Subscribers.Count == 0)
        {
            _timer?.Stop(); // nothing visible breathes: the clock is idle
        }
    }
}

/// <summary>
/// 6.5-m3 — a stable coloured health dot with a gentle breathing halo: healthy green, degraded amber, failed red,
/// inactive gray (static, no halo). Theme status colours (Palette: healthy, warning, error, muted); the text and
/// tooltip carry the meaning too. Hidden lights are visually idle; reduced motion → static halo.
/// </summary>
public sealed class HealthLight : FrameworkElement
{
    public static readonly DependencyProperty HealthProperty = DependencyProperty.Register(nameof(Health), typeof(PulsatorHealth), typeof(HealthLight),
        new FrameworkPropertyMetadata(PulsatorHealth.Inactive, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((HealthLight)d).UpdateAnimation()));

    public static readonly DependencyProperty DotSizeProperty = DependencyProperty.Register(nameof(DotSize), typeof(double), typeof(HealthLight),
        new FrameworkPropertyMetadata(10.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public HealthLight()
    {
        Loaded += (_, _) =>
        {
            Palette.Changed += OnTheme;
            UpdateAnimation();
        };
        Unloaded += (_, _) =>
        {
            Palette.Changed -= OnTheme;
            BreathingClock.Unsubscribe(this);
        };
        IsVisibleChanged += (_, _) => UpdateAnimation();
    }

    public PulsatorHealth Health { get => (PulsatorHealth)GetValue(HealthProperty); set => SetValue(HealthProperty, value); }

    public double DotSize { get => (double)GetValue(DotSizeProperty); set => SetValue(DotSizeProperty, value); }

    private bool Breathes => Health != PulsatorHealth.Inactive && IsVisible && IsLoaded && SystemParameters.ClientAreaAnimation;

    private void OnTheme(object? sender, EventArgs e) => InvalidateVisual();

    private void UpdateAnimation()
    {
        if (Breathes)
        {
            BreathingClock.Subscribe(this);
        }
        else
        {
            BreathingClock.Unsubscribe(this);
        }

        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => new(DotSize * 2.4, DotSize * 2.4);

    protected override void OnRender(DrawingContext dc)
    {
        Brush brush = Health switch
        {
            PulsatorHealth.Healthy => Palette.Green,
            PulsatorHealth.Degraded => Palette.Warning,
            PulsatorHealth.Failed => Palette.Error,
            _ => Palette.Stale,
        };
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var radius = DotSize / 2;
        if (Health != PulsatorHealth.Inactive)
        {
            // Halo: static under reduced motion, breathing otherwise (one shared phase).
            var phase = Breathes ? BreathingClock.Phase : 0.5;
            var halo = brush.CloneCurrentValue();
            halo.Opacity = 0.10 + (0.22 * phase);
            halo.Freeze();
            dc.DrawEllipse(halo, null, center, radius * (1.35 + (0.35 * phase)), radius * (1.35 + (0.35 * phase)));
        }

        dc.DrawEllipse(brush, null, center, radius, radius);
    }
}
