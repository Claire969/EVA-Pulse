using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using EvaPulse.Presentation;
using EvaPulse.Presentation.Pulsator;

namespace EvaPulse.App;

/// <summary>
/// 6.5-m3 — opt-in Pulsator notifications: a Windows system sound and / or a short taskbar flash of the window that shows
/// the Pulsator (three flashes, never focus stealing), only on an alarm transition (and its recovery when asked). No
/// repeated storm: at most one notification per probe and kind every 30 s. Paused / stopped / unavailable /
/// discovering / sleeping probes never transition (the policy is m2's). The lights shake is done by the visible view.
/// </summary>
internal sealed class PulsatorNotifier
{
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(30);
    private readonly MainViewModel _main;
    private readonly HashSet<PulsatorViewModel> _attached = [];
    private readonly Dictionary<(PulsatorSlotViewModel, bool), DateTime> _last = [];

    public PulsatorNotifier(MainViewModel main)
    {
        _main = main;
        _main.Pulsators.CollectionChanged += OnPulsatorsChanged;
        Sync();
    }

    private void OnPulsatorsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Sync();

    private void Sync()
    {
        foreach (var pulsator in _main.Pulsators.Where(p => !_attached.Contains(p)).ToArray())
        {
            pulsator.AlertChanged += OnAlertChanged;
            _attached.Add(pulsator);
        }

        foreach (var gone in _attached.Where(p => !_main.Pulsators.Contains(p)).ToArray())
        {
            gone.AlertChanged -= OnAlertChanged;
            _attached.Remove(gone);
        }
    }

    private void OnAlertChanged(object? sender, PulsatorAlertEventArgs e)
    {
        var settings = e.Slot.Config.Alerts;
        var raise = e.Transition.IsRaise;
        if (!settings.Enabled || (!raise && !(e.Transition.IsRecovery && settings.NotifyRecovery)))
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (_last.TryGetValue((e.Slot, raise), out var previous) && now - previous < Quiet)
        {
            return; // no alarm storm
        }

        _last[(e.Slot, raise)] = now;
        if (settings.Sound)
        {
            (raise ? System.Media.SystemSounds.Exclamation : System.Media.SystemSounds.Asterisk).Play();
        }

        if (settings.Flash && sender is PulsatorViewModel pulsator)
        {
            Flash(WindowOf(pulsator), raise ? 3u : 1u);
        }
    }

    /// <summary>The detached window of this Pulsator, otherwise the main window (docked in the Workspace).</summary>
    private static Window? WindowOf(PulsatorViewModel pulsator) =>
        Application.Current?.Windows.OfType<FloatingModuleWindow>().FirstOrDefault(w => ReferenceEquals(w.DataContext, pulsator))
        ?? Application.Current?.MainWindow;

    private static void Flash(Window? window, uint count)
    {
        if (window is null)
        {
            return;
        }

        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var info = new FlashInfo
        {
            Size = (uint)Marshal.SizeOf<FlashInfo>(),
            Window = handle,
            Flags = FlashTray,
            Count = count,
            Timeout = 0,
        };
        FlashWindowEx(ref info); // taskbar button only: no activation, no focus change
    }

    private const uint FlashTray = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public IntPtr Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashInfo info);
}
