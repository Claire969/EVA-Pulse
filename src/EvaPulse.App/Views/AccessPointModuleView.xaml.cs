using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.App.Views;

/// <summary>Module 01 — Access Point, compact. Dragged by its grip handle; adapts to narrow zones.</summary>
public partial class AccessPointModuleView : UserControl
{
    /// <summary>Drag-and-drop data format carrying a module id.</summary>
    public const string ModuleFormat = "EvaPulse.ModuleId";

    private Point _dragStart;
    private bool _pressed;
    private AccessPointModuleViewModel? _viewModel;

    public AccessPointModuleView()
    {
        InitializeComponent();
        WidgetMetricsProbe.Attach(this); // Phase 6.3.1: content-aware zone minimums and Auto Fit
        SizeChanged += (_, _) => Adapt();
        ReadStrip.SizeChanged += (_, _) => UpdateStrip();
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>Raised when a module drag starts (true) and ends (false): the workspace reveals empty zones meanwhile.</summary>
    public static event EventHandler<bool>? DraggingChanged;

    internal static void RaiseDragging(bool dragging) => DraggingChanged?.Invoke(null, dragging);

    /// <summary>Narrow zones: smaller gauge (never larger than 200 px). Name, % and dBm always stay visible.</summary>
    private void Adapt()
    {
        var size = Math.Clamp(ActualWidth - 30, 130, 200);
        Gauge.Width = size;
        Gauge.Height = size * 0.9;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelChanged;
            _viewModel.SettingsRequested -= OnSettingsRequested;
        }

        _viewModel = e.NewValue as AccessPointModuleViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelChanged;
            _viewModel.SettingsRequested += OnSettingsRequested;
            UpdateStrip();
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AccessPointModuleViewModel.IsEditing) when _viewModel is { IsEditing: true }:
                Dispatcher.InvokeAsync(() =>
                {
                    AliasBox.Focus();
                    AliasBox.SelectAll();
                });
                break;
            case nameof(AccessPointModuleViewModel.ReadProgress):
            case nameof(AccessPointModuleViewModel.ReadState):
                UpdateStrip();
                break;
        }
    }

    /// <summary>Strip width follows the progress toward the next read; colour follows the read state.</summary>
    private void UpdateStrip()
    {
        if (_viewModel is null)
        {
            return;
        }

        var state = _viewModel.ReadState;
        ReadStrip.Visibility = state == ReadCycleState.Idle ? Visibility.Hidden : Visibility.Visible;
        ReadFill.Background = state switch
        {
            ReadCycleState.Error => Palette.Error,
            ReadCycleState.Reading => Palette.Warning,
            ReadCycleState.Stale => Palette.Stale,
            _ => Palette.Cyan,
        };
        var fraction = state is ReadCycleState.Error or ReadCycleState.Stale ? 1 : _viewModel.ReadProgress;
        ReadFill.Width = Math.Max(0, ReadStrip.ActualWidth * fraction);
    }

    private void OnAliasKeyDown(object sender, KeyEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            _viewModel.SaveAliasCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _viewModel.CancelRenameCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnCopyBssid(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || _viewModel.Bssid.Length < 12)
        {
            return;
        }

        try
        {
            Clipboard.SetText(_viewModel.Bssid);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // Clipboard busy: the BSSID can still be selected and copied by hand.
        }
    }

    /// <summary>Header Settings: the module's own options (display style, Wi-Fi refresh, sound, names, zone).</summary>
    private void OnSettingsRequested(object? sender, EventArgs e)
    {
        if (IsVisible && HeaderActions.ContextMenu is { } menu) // Phase 6.3.2: the menu opens on the active presentation only
        {
            menu.DataContext = DataContext;
            menu.PlacementTarget = HeaderActions.SettingsAnchor;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    private void OnHandleDown(object sender, MouseButtonEventArgs e)
    {
        // Phase 6.3: floating — the grip moves the window and can dock it into a workspace zone.
        if (_viewModel is { IsWindowed: true } floating && Window.GetWindow(this) is { } window)
        {
            e.Handled = true;
            ModuleDragging.MoveFloating(window, floating);
            return;
        }

        _dragStart = e.GetPosition(this);
        _pressed = true;
    }

    private void OnHandleMove(object sender, MouseEventArgs e)
    {
        if (!_pressed || e.LeftButton != MouseButtonState.Pressed)
        {
            _pressed = false;
            return;
        }

        var delta = e.GetPosition(this) - _dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _pressed = false;
        if (_viewModel is { IsWindowed: false } docked)
        {
            ModuleDragging.StartDockedDrag(DragHandle, docked); // zone → move; outside the shell → detach
        }
    }
}
