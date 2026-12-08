using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using EvaPulse.Presentation;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.App;

/// <summary>
/// Phase 6.2.2 — the common window host of every instrument (Access Point, IP Configuration instances, later modules):
/// at most one <see cref="FloatingModuleWindow"/> per open module, never a second view model or probe.
/// </summary>
/// <remarks>
/// Phase 6.3.2-a1 (supersedes the 6.3.2 outgoing / incoming window sets): a widget's window is <b>independent of the
/// shell mode</b>. It is created when the widget is put in a window (Detach, recall, opening), hidden — not closed — when
/// the widget is hidden (same HWND, position, size, pin, view model, draft, monitoring), shown again when it is shown,
/// and closed only when the widget is docked or closed. Expanding, collapsing, moving, hiding or restoring the shell
/// changes nothing here: no Hide / Show, no close / recreate, no activation, no move, no z-order change. Windows have no
/// owner, so the shell's minimise / hide never carries them along.
/// </remarks>
internal sealed class ModuleWindowHost
{
    private readonly MainViewModel _viewModel;
    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<HostedModule, FloatingModuleWindow> _windows = new();
    // Subscriptions per open module, removed when the module is closed (a closed instance must not be kept alive here).
    private readonly Dictionary<HostedModule, EventHandler> _watched = new();
    private bool _syncing;
    private bool _again;

    private readonly Func<WindowBounds?> _dockBounds;
    private readonly Func<WindowBounds, WindowBounds> _workAreaOf;

    /// <param name="viewModel">Application view model.</param>
    /// <param name="dispatcher">UI dispatcher.</param>
    /// <param name="dockBounds">Current Pulse Dock bounds (DIPs), for a first placement below the collapsed shell.</param>
    /// <param name="workAreaOf">Work area (DIPs) of the monitor nearest to a rectangle.</param>
    public ModuleWindowHost(MainViewModel viewModel, Dispatcher dispatcher, Func<WindowBounds?> dockBounds, Func<WindowBounds, WindowBounds> workAreaOf)
    {
        _viewModel = viewModel;
        _dispatcher = dispatcher;
        _dockBounds = dockBounds;
        _workAreaOf = workAreaOf;
        viewModel.ModulesChanged += (_, _) => Sync();
    }

    /// <summary>Creates the windows of the modules shown at start-up, without taking the focus.</summary>
    public void Start() => Sync();

    /// <summary>Number of windows currently hosted (diagnostics).</summary>
    public int WindowCount => _windows.Count;

    /// <summary>
    /// Reconciles windows with the modules' presentations only: a window per open module in a window (created once);
    /// hidden widgets keep their (hidden) window; docked or closed widgets have none. Idempotent: a call that changes
    /// nothing touches no window.
    /// </summary>
    public void Sync()
    {
        if (_syncing)
        {
            _again = true; // a change raised while reconciling is applied right after, never re-entrantly
            return;
        }

        _syncing = true;
        try
        {
            var passes = 0;
            do
            {
                _again = false;
                SyncOnce();
            }
            while (_again && ++passes < 4); // bounded: a pass that changes nothing raises nothing
        }
        finally
        {
            _syncing = false;
        }
    }

    private void SyncOnce()
    {
        var open = _viewModel.OpenModules;
        foreach (var module in open)
        {
            if (!_watched.ContainsKey(module))
            {
                EventHandler activate = (_, _) => Activate(module);
                _watched[module] = activate;
                module.WindowActivationRequested += activate;
                module.PropertyChanged += OnModuleChanged;
            }
        }

        // Closed or docked: the window closes (presentation change only: the instance is not released).
        foreach (var (module, window) in _windows.ToList())
        {
            if (!open.Contains(module) || !module.IsFloating)
            {
                _windows.Remove(module);
                window.ClosingByCode = true;
                window.Close();
            }
        }

        foreach (var module in open.Where(m => m.IsFloating))
        {
            if (_windows.TryGetValue(module, out var existing))
            {
                ApplyVisibility(module, existing);
                continue;
            }

            if (module.IsHidden)
            {
                continue; // created when it is first shown (no window for a widget that was never on screen)
            }

            PlaceFirst(module);
            var window = new FloatingModuleWindow(module, _viewModel.SaveModuleWindow) { ShowActivated = false };
            window.Closed += (_, _) =>
            {
                if (_windows.TryGetValue(module, out var current) && ReferenceEquals(current, window))
                {
                    _windows.Remove(module);
                }
            };
            _windows[module] = window;
            window.Show();
            window.ApplyMinimized();
        }

        foreach (var (module, activate) in _watched.ToList())
        {
            if (!open.Contains(module))
            {
                module.WindowActivationRequested -= activate;
                module.PropertyChanged -= OnModuleChanged;
                _watched.Remove(module);
            }
        }
    }

    /// <summary>Hidden ⇄ shown: the same window is hidden or shown again (never re-created, never activated here).</summary>
    private static void ApplyVisibility(HostedModule module, FloatingModuleWindow window)
    {
        if (module.IsHidden)
        {
            if (window.IsVisible)
            {
                window.HideKeepingPlace();
            }

            return;
        }

        if (!window.IsVisible)
        {
            window.ShowKeepingPlace();
        }

        window.ApplyMinimized();
    }

    /// <summary>
    /// First appearance or a placement from an older session: remembered bounds (pulled back into a monitor if that one is
    /// gone or rescaled); none yet → just below Pulse Dock while the shell is collapsed (cascaded away from windows
    /// already there), otherwise centred by the window.
    /// </summary>
    private void PlaceFirst(HostedModule module)
    {
        if (module.Bounds is { } saved)
        {
            var clamped = ShellPlacement.Clamp(saved, _workAreaOf(saved));
            if (clamped != saved)
            {
                module.Bounds = clamped;
            }

            return;
        }

        if (!module.IsCompactMode || _dockBounds() is not { } dock)
        {
            return; // the window centres itself, then remembers where it is
        }

        var metrics = module.Metrics;
        var occupied = _windows.Values.Where(w => w.IsVisible)
            .Select(w => new WindowBounds(w.Left, w.Top, w.ActualWidth, w.ActualHeight)).ToList();
        module.Bounds = ShellPlacement.BelowDock(dock, _workAreaOf(dock), metrics.PreferredWidth + 16, metrics.PreferredHeight + 16, occupied);
    }

    /// <summary>Quit: windows close without releasing their modules (the layout keeps them for the next start).</summary>
    public void CloseAll()
    {
        foreach (var window in _windows.Values.ToList())
        {
            window.ClosingByCode = true;
            window.Close();
        }
    }

    private void OnModuleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is HostedModule module && e.PropertyName == nameof(HostedModule.IsMinimized) && _windows.TryGetValue(module, out var window)
            && !module.IsHidden)
        {
            window.ApplyMinimized();
        }
    }

    /// <summary>
    /// Deferred to ApplicationIdle (Phase 6.2.1): a click on Detach, Launcher or palette must finish first, otherwise
    /// WPF hands the focus back to the window that was clicked. Topmost is never touched. Only explicit user actions
    /// raise this; a shell mode switch never does.
    /// </summary>
    private void Activate(HostedModule module)
    {
        if (!_windows.ContainsKey(module))
        {
            Sync(); // window not created yet (event order): create it now, exactly once
        }

        if (_windows.TryGetValue(module, out var window))
        {
            _dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(window.BringToFront));
        }
    }
}
