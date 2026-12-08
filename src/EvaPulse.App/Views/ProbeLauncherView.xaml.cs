using System;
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
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += (_, _) => SyncAttachment();
        Unloaded += (_, _) => SetAttached(false);
        Loaded += (_, _) => SyncAttachment();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        SetAttached(false);
        if (_viewModel is not null)
        {
            _viewModel.SettingsRequested -= OnMoreRequested;
        }

        _viewModel = e.NewValue as ProbeLauncherViewModel;
        if (_viewModel is not null)
        {
            _viewModel.SettingsRequested += OnMoreRequested;
        }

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

    /// <summary>Header More (⋯): Pause / Resume all, Probe Manager.</summary>
    private void OnMoreRequested(object? sender, EventArgs e)
    {
        if (IsVisible && HeaderActions.ContextMenu is { } menu)
        {
            menu.DataContext = DataContext;
            menu.PlacementTarget = HeaderActions.SettingsAnchor;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }
}
