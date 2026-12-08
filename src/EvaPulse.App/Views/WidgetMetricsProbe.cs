using System;
using System.Windows;
using System.Windows.Threading;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.App.Views;

/// <summary>
/// Phase 6.3.1: measures a widget's content height at its declared minimum and preferred widths and reports it to its
/// view model (<see cref="HostedModule.ReportMeasuredHeights"/>). Runs when the view loads, when its data changes and
/// when its height changes without a width change (expand / collapse, notices) — never because the zone stretched it,
/// so the workspace constraints cannot feed back into the layout.
/// </summary>
internal static class WidgetMetricsProbe
{
    public static void Attach(FrameworkElement view)
    {
        var pending = false;
        void Schedule()
        {
            if (pending)
            {
                return;
            }

            pending = true;
            view.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                pending = false;
                Report(view);
            }));
        }

        view.Loaded += (_, _) => Schedule();
        view.DataContextChanged += (_, _) => Schedule();
        view.SizeChanged += (_, e) =>
        {
            if (e.HeightChanged && !e.WidthChanged)
            {
                Schedule();
            }
        };
    }

    private static void Report(FrameworkElement view)
    {
        if (!view.IsLoaded || !view.IsVisible || view.DataContext is not HostedModule module)
        {
            return;
        }

        var metrics = module.Metrics;
        view.Measure(new Size(metrics.MinWidth, double.PositiveInfinity));
        var atMinimum = view.DesiredSize.Height;
        view.Measure(new Size(metrics.PreferredWidth, double.PositiveInfinity));
        var atPreferred = view.DesiredSize.Height;
        view.InvalidateMeasure(); // the next layout pass measures it again with the real constraint
        module.ReportMeasuredHeights(atMinimum, atPreferred);
    }
}
