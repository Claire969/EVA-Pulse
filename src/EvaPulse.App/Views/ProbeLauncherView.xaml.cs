using System.Windows;
using System.Windows.Controls;
using EvaPulse.Presentation.Probes;

namespace EvaPulse.App.Views;

/// <summary>
/// Phase 6.4.1 — Probe Launcher view. Rows refresh (bounded, shared pump) only while this view is visible; hiding,
/// minimising or closing its window detaches it, so no UI work or animation is left running. Never touches probes.
/// </summary>
public partial class ProbeLauncherView : UserControl
{
    private ProbeLauncherViewModel? _viewModel;
    private bool _attached;

    public ProbeLauncherView()
    {
        InitializeComponent();
        WidgetMetricsProbe.Attach(this); // 6.5-r3: content-aware zone minimums when docked
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += (_, _) => SyncAttachment();
        Unloaded += (_, _) => SetAttached(false);
        Loaded += (_, _) => SyncAttachment();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        SetAttached(false);
        _viewModel = e.NewValue as ProbeLauncherViewModel;
        SyncAttachment();
    }

    private void SyncAttachment() => SetAttached(_viewModel is not null && IsLoaded && IsVisible);

    private void SetAttached(bool attached)
    {
        if (attached == _attached || _viewModel is null && attached)
        {
            return;
        }

        _attached = attached;
        if (attached)
        {
            ProbeRefreshPump.Attach(_viewModel!.Monitor, Dispatcher);
        }
        else if (_viewModel is not null)
        {
            ProbeRefreshPump.Detach(_viewModel.Monitor);
        }
    }
}
