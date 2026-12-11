using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using EvaPulse.Presentation.Pulsator;

namespace EvaPulse.App.Views;

/// <summary>
/// Phase 6.5-m1 — Pulsator view. Pure presentation: never starts, stops or changes monitoring by itself. Header, grip and
/// More menu: <see cref="ModuleShellHeader"/> (6.5-r2). 6.5-m3: Simple / Advanced layouts of the same live instance, and
/// the opt-in "shake lights" notification (a visible view only; none under reduced motion).
/// </summary>
public partial class PulsatorView : UserControl
{
    private PulsatorViewModel? _viewModel;

    public PulsatorView()
    {
        InitializeComponent();
        WidgetMetricsProbe.Attach(this); // 6.5-r3: content-aware zone minimums when docked
        DataContextChanged += (_, e) =>
        {
            if (_viewModel is not null)
            {
                _viewModel.AlertChanged -= OnAlertChanged;
            }

            _viewModel = e.NewValue as PulsatorViewModel;
            if (_viewModel is not null)
            {
                _viewModel.AlertChanged += OnAlertChanged;
            }
        };
        Unloaded += (_, _) =>
        {
            if (_viewModel is not null)
            {
                _viewModel.AlertChanged -= OnAlertChanged;
            }
        };
        Loaded += (_, _) =>
        {
            if (_viewModel is not null)
            {
                _viewModel.AlertChanged -= OnAlertChanged;
                _viewModel.AlertChanged += OnAlertChanged;
            }
        };
    }

    private void OnAlertChanged(object? sender, PulsatorAlertEventArgs e)
    {
        var settings = e.Slot.Config.Alerts;
        if (!IsVisible || !settings.Shake || !e.Transition.IsRaise || !SystemParameters.ClientAreaAnimation)
        {
            return;
        }

        // A restrained shake (≈ 0.4 s, 4 DIP) of the visible lights only — never the window, never focus.
        foreach (var lights in FindLights(this))
        {
            if (lights.IsVisible && lights.RenderTransform is TranslateTransform transform)
            {
                var shake = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(420) };
                foreach (var (ms, x) in new[] { (0, 0d), (70, 4d), (140, -4d), (210, 3d), (280, -2d), (350, 1d), (420, 0d) })
                {
                    shake.KeyFrames.Add(new LinearDoubleKeyFrame(x, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms))));
                }

                transform.BeginAnimation(TranslateTransform.XProperty, shake);
            }
        }
    }

    private static System.Collections.Generic.IEnumerable<FrameworkElement> FindLights(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement { Name: "LightsRoot" } element)
            {
                yield return element;
            }

            foreach (var nested in FindLights(child))
            {
                yield return nested;
            }
        }
    }
}
