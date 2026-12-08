using System;
using System.Windows.Threading;
using EvaPulse.Presentation.Probes;

namespace EvaPulse.App.Views;

/// <summary>
/// Phase 6.4.1: one bounded UI refresh (~8 Hz) for the Probe Launcher and the Probe Manager together, running only
/// while at least one of them is shown. It reads in-memory snapshots only (no network work). Stopped when the last
/// view detaches, so nothing keeps running after close, hide or shutdown.
/// </summary>
internal static class ProbeRefreshPump
{
    private static DispatcherTimer? _timer;
    private static ProbeMonitorViewModel? _monitor;
    private static int _users;

    public static void Attach(ProbeMonitorViewModel monitor, Dispatcher dispatcher)
    {
        monitor.Attach();
        _monitor = monitor;
        if (_users++ == 0)
        {
            _timer = new DispatcherTimer(ProbeMonitorViewModel.RefreshPeriod, DispatcherPriority.Background,
                (_, _) => _monitor?.Refresh(), dispatcher);
            _timer.Start();
        }
    }

    public static void Detach(ProbeMonitorViewModel monitor)
    {
        if (_users == 0)
        {
            return;
        }

        monitor.Detach();
        if (--_users == 0)
        {
            _timer?.Stop();
            _timer = null;
            _monitor = null;
        }
    }
}
