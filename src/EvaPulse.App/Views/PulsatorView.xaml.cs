using System;
using System.Windows;
using System.Windows.Controls;
using EvaPulse.Presentation.Pulsator;

namespace EvaPulse.App.Views;

/// <summary>Phase 6.5-m1 — Pulsator view. Pure presentation: never starts, stops or changes monitoring by itself.</summary>
public partial class PulsatorView : UserControl
{
    private PulsatorViewModel? _viewModel;

    public PulsatorView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.SettingsRequested -= OnMoreRequested;
        }

        _viewModel = e.NewValue as PulsatorViewModel;
        if (_viewModel is not null)
        {
            _viewModel.SettingsRequested += OnMoreRequested;
        }
    }

    /// <summary>Header More (⋯): Play / Pause / Stop.</summary>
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
