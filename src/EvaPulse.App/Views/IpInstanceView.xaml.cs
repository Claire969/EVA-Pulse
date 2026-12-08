using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using EvaPulse.Presentation.IpConfig;

namespace EvaPulse.App.Views;

/// <summary>Module 02 — IP Configuration instance, compact (~330 DIPs). Same view docked or in a floating window.</summary>
public partial class IpInstanceView : UserControl
{
    private Point _dragStart;
    private bool _pressed;
    private IpInstanceViewModel? _viewModel;

    public IpInstanceView()
    {
        InitializeComponent();
        WidgetMetricsProbe.Attach(this); // Phase 6.3.1: content-aware zone minimums and Auto Fit
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.FocusLastOctetRequested -= OnFocusLastOctet;
            _viewModel.AttentionRequested -= OnAttention;
            _viewModel.CopyRequested -= OnCopyRequested;
            _viewModel.SettingsRequested -= OnSettingsRequested;
        }

        _viewModel = e.NewValue as IpInstanceViewModel;
        if (_viewModel is not null)
        {
            _viewModel.FocusLastOctetRequested += OnFocusLastOctet;
            _viewModel.AttentionRequested += OnAttention;
            _viewModel.CopyRequested += OnCopyRequested;
            _viewModel.SettingsRequested += OnSettingsRequested;
        }
    }

    /// <summary>After "Load DHCP": the last octet is selected; the whole address stays editable.</summary>
    private void OnFocusLastOctet(object? sender, EventArgs e)
    {
        if (IsVisible) // Phase 6.3.2: only the active presentation reacts (a hidden docked view never does)
        {
            Dispatcher.InvokeAsync(AddressBox.SelectLastOctet, DispatcherPriority.Input);
        }
    }

    /// <summary>Leaving a field: from now on its error (if any) is shown.</summary>
    private void OnFieldLeft(object? sender, EventArgs e)
    {
        if (sender is EvaPulse.App.Controls.Ipv4Box { Tag: DraftField field })
        {
            _viewModel?.Touch(field);
        }
    }

    /// <summary>Copy row action: the view model gives the draft value, the view owns the clipboard.</summary>
    private static void OnCopyRequested(object? sender, string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // Clipboard busy: the value can still be selected by hand.
        }
    }

    /// <summary>The existing instance is shown instead of a duplicate: scroll to it and flash its border.</summary>
    private void OnAttention(object? sender, EventArgs e)
    {
        if (!IsVisible)
        {
            return; // Phase 6.3.2: inactive presentation
        }

        BringIntoView();
        var flash = new DoubleAnimation(0.3, 1, TimeSpan.FromMilliseconds(300)) { AutoReverse = false, RepeatBehavior = new RepeatBehavior(3) };
        Frame.BeginAnimation(OpacityProperty, flash);
    }

    /// <summary>Header Settings: this instance's own options (no global dialog).</summary>
    private void OnSettingsRequested(object? sender, EventArgs e)
    {
        if (IsVisible && HeaderActions.ContextMenu is { } menu) // Phase 6.3.2: the menu opens on the active presentation only
        {
            menu.DataContext = _viewModel;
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
        if (!_pressed || e.LeftButton != MouseButtonState.Pressed || _viewModel is not { IsWindowed: false } vm)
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
        ModuleDragging.StartDockedDrag(DragHandle, vm); // zone → move; outside the shell → detach
    }
}
