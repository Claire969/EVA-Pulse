using System;
using System.Windows;
using EvaPulse.App.Views;
using EvaPulse.Presentation.Probes;

namespace EvaPulse.App;

/// <summary>
/// Phase 6.4.1 — Probe Manager: one reusable non-modal window (no owner: independent of the shell's visibility). Rows
/// refresh through the shared bounded pump only while it is shown; closing it detaches everything (no handler or
/// animation left). Opening or closing it never creates, stops or restarts a probe.
/// </summary>
public partial class ProbeManagerWindow : Window
{
    private readonly ProbeMonitorViewModel _monitor;
    private bool _attached;

    public ProbeManagerWindow(ProbeMonitorViewModel monitor)
    {
        InitializeComponent();
        _monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
        DataContext = monitor;
        IsVisibleChanged += (_, _) => SetAttached(IsVisible && WindowState != WindowState.Minimized);
        StateChanged += (_, _) => SetAttached(IsVisible && WindowState != WindowState.Minimized);
        Closed += (_, _) =>
        {
            SetAttached(false);
            DataContext = null;
        };
    }

    /// <summary>Shows the window (restoring it if minimised) and brings it forward.</summary>
    public void BringToFront()
    {
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    private void SetAttached(bool attached)
    {
        if (attached == _attached)
        {
            return;
        }

        _attached = attached;
        if (attached)
        {
            ProbeRefreshPump.Attach(_monitor, Dispatcher);
        }
        else
        {
            ProbeRefreshPump.Detach(_monitor);
        }
    }
}
