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
    private IpInstanceViewModel? _viewModel;

    public IpInstanceView()
    {
        InitializeComponent();
        WidgetMetricsProbe.Attach(this); // Phase 6.3.1: content-aware zone minimums and Auto Fit
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += (_, _) => FollowOverlay(); // r5.4.4: dock / detach / shown again: the open overlay follows
        Loaded += (_, _) => FollowOverlay();
    }

    /// <summary>r5.4.4: the visible view of the instance shows its Configuration Overlay anchored to itself.</summary>
    private void OnOverlayRequested(object? sender, OverlayRequestEventArgs e)
    {
        if (!e.Handled && IsVisible && EvaPulse.App.ConfigurationOverlayHost.Show(this, e.Overlay))
        {
            e.Handled = true;
        }
    }

    private void FollowOverlay()
    {
        if (IsVisible && _viewModel?.Overlay is { } overlay)
        {
            EvaPulse.App.ConfigurationOverlayHost.Reanchor(this, overlay);
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.FocusLastOctetRequested -= OnFocusLastOctet;
            _viewModel.AttentionRequested -= OnAttention;
            _viewModel.CopyRequested -= OnCopyRequested;
            _viewModel.OverlayRequested -= OnOverlayRequested;
        }

        _viewModel = e.NewValue as IpInstanceViewModel;
        if (_viewModel is not null)
        {
            _viewModel.FocusLastOctetRequested += OnFocusLastOctet;
            _viewModel.AttentionRequested += OnAttention;
            _viewModel.CopyRequested += OnCopyRequested;
            _viewModel.OverlayRequested += OnOverlayRequested;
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

    // ----- r5.2.1: Simple inline editing (closing a field never applies anything) ---------------------------------

    /// <summary>A Simple field opened: its first box takes the keyboard focus.</summary>
    private void OnSimpleEditorShown(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is FrameworkElement editor && e.NewValue is true)
        {
            Dispatcher.InvokeAsync(() => editor.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)), DispatcherPriority.Input);
        }
    }

    /// <summary>Focus left the open field (not to another box of the same field): it closes; the draft is kept.</summary>
    private void OnSimpleEditorLeft(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is FrameworkElement editor && editor.IsVisible
            && !(e.NewFocus is DependencyObject next && editor.IsAncestorOf(next)))
        {
            _viewModel?.EndSimpleEditCommand.Execute(null);
        }
    }

    /// <summary>Enter or Escape closes the open field. Neither applies anything.</summary>
    private void OnSimpleEditorKey(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Escape)
        {
            _viewModel?.EndSimpleEditCommand.Execute(null);
            e.Handled = true;
        }
    }
}
