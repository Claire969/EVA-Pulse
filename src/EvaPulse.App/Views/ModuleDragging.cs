using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.App.Views;

/// <summary>
/// Phase 6.3 — the visible workspace as a dock target for windows other than the shell (floating module windows). One
/// shell, so at most one registered view.
/// </summary>
internal static class DockTargets
{
    private static WeakReference<WorkspaceView>? _view;

    public static void Register(WorkspaceView view) => _view = new WeakReference<WorkspaceView>(view);

    public static void Unregister(WorkspaceView view)
    {
        if (_view is not null && _view.TryGetTarget(out var current) && ReferenceEquals(current, view))
        {
            _view = null;
        }
    }

    private static WorkspaceView? View => _view is not null && _view.TryGetTarget(out var view) ? view : null;

    /// <summary>Zone under the mouse pointer, when the expanded workspace is visible there; otherwise null.</summary>
    public static DockZone? ZoneAtCursor() =>
        View is { } view && ModuleDragging.CursorPixels() is { } point ? view.ZoneAtScreen(point) : null;

    /// <summary>Highlights (or clears with null) the target zone.</summary>
    public static void Highlight(DockZone? zone) => View?.Workspace?.HighlightZone(zone);
}

/// <summary>
/// Phase 6.3 — Drag &amp; Detach / Redock gestures (decisions in <see cref="ModuleDrop"/>):
/// a docked module dragged by its grip and released outside the shell opens in its own window near the release point;
/// a floating module moved by its grip and released over a visible workspace zone docks there. The same view model
/// instance is used throughout (no second window, probe or draft). More &gt; Dock / Detach stays the explicit,
/// accessible alternative.
/// </summary>
internal static class ModuleDragging
{
    private static bool _droppedInside;

    /// <summary>A workspace zone accepted the current drop (the move is done; no detach).</summary>
    public static void MarkDroppedInside() => _droppedInside = true;

    /// <summary>
    /// Docked module: OLE drag of its id (zones accept it). Escape cancels. Released outside the shell window → detach
    /// near the point; released on any other place of the shell (toolbar, header, gap) → nothing.
    /// </summary>
    public static void StartDockedDrag(FrameworkElement source, HostedModule module)
    {
        var shell = Window.GetWindow(source);
        var cancelled = false;
        void OnQuery(object sender, QueryContinueDragEventArgs e)
        {
            if (e.EscapePressed)
            {
                cancelled = true;
                e.Action = DragAction.Cancel;
                e.Handled = true;
            }
        }

        _droppedInside = false;
        DragDrop.AddQueryContinueDragHandler(source, OnQuery);
        AccessPointModuleView.RaiseDragging(true);
        try
        {
            DragDrop.DoDragDrop(source, new DataObject(AccessPointModuleView.ModuleFormat, module.Id), DragDropEffects.Move);
        }
        finally
        {
            DragDrop.RemoveQueryContinueDragHandler(source, OnQuery);
            AccessPointModuleView.RaiseDragging(false);
        }

        if (CursorPixels() is not { } release || shell is null)
        {
            return; // no release point: never detach on a guess
        }

        var inside = shell.IsVisible && Contains(shell, release);
        if (ModuleDrop.Decide(cancelled, _droppedInside, inside) != DockedDragOutcome.Detach
            || module.IsWindowed || !module.DetachCommand.CanExecute(null))
        {
            return;
        }

        if (WorkAreaDips(shell, release) is { } area && ToDips(shell, release) is { } dip)
        {
            module.Bounds = ModuleDrop.PlaceNear(dip.X, dip.Y, module.Bounds, area); // Phase 6.3.2-a1: the one desktop placement
        }

        // After the OLE loop has fully unwound: the window host creates the window for the same instance.
        shell.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => module.DetachCommand.Execute(null)));
    }

    /// <summary>
    /// Floating module moved by its grip: a normal window move (Windows' own move loop); while over a visible workspace
    /// zone that zone is highlighted, and releasing there docks the module. Escape (window back in place) docks nothing.
    /// </summary>
    public static void MoveFloating(Window window, HostedModule module)
    {
        double left = window.Left, top = window.Top;
        void OnMoved(object? sender, EventArgs e) => DockTargets.Highlight(DockTargets.ZoneAtCursor());
        window.LocationChanged += OnMoved;
        try
        {
            window.DragMove();
        }
        catch (InvalidOperationException)
        {
            // The button was released before the move loop started: nothing to do.
        }
        finally
        {
            window.LocationChanged -= OnMoved;
        }

        var zone = DockTargets.ZoneAtCursor();
        DockTargets.Highlight(null);
        var moved = Math.Abs(window.Left - left) > 1 || Math.Abs(window.Top - top) > 1;
        if (ModuleDrop.ShouldDock(zone, moved) && zone is { } target)
        {
            window.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => module.MoveTo(target)));
        }
    }

    // ----- Win32 helpers (device pixels) --------------------------------------------------------------------

    internal static Point? CursorPixels() => GetCursorPos(out var p) ? new Point(p.X, p.Y) : null;

    private static bool Contains(Window window, Point pixels)
    {
        var handle = new WindowInteropHelper(window).Handle;
        return handle != IntPtr.Zero && GetWindowRect(handle, out var r)
               && pixels.X >= r.Left && pixels.X < r.Right && pixels.Y >= r.Top && pixels.Y < r.Bottom;
    }

    private static Point? ToDips(Visual reference, Point pixels) =>
        PresentationSource.FromVisual(reference)?.CompositionTarget is { } target ? target.TransformFromDevice.Transform(pixels) : null;

    /// <summary>Work area (taskbar excluded) of the monitor holding a point, in DIPs.</summary>
    private static WindowBounds? WorkAreaDips(Visual reference, Point pixels)
    {
        var monitor = MonitorFromPoint(new NativePoint { X = (int)pixels.X, Y = (int)pixels.Y }, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)
            || ToDips(reference, new Point(info.Work.Left, info.Work.Top)) is not { } a
            || ToDips(reference, new Point(info.Work.Right, info.Work.Bottom)) is not { } b)
        {
            return null;
        }

        return new WindowBounds(a.X, a.Y, b.X - a.X, b.Y - a.Y);
    }

    private const int MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public int Flags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
