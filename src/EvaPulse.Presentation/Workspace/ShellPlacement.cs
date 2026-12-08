using EvaPulse.Presentation.IpConfig;

namespace EvaPulse.Presentation.Workspace;

/// <summary>
/// Phase 6.3.2 — pure placement rules of the dual-mode shell (unit-tested; the views supply monitor work areas in DIPs,
/// negative coordinates included). Nothing here moves a window by itself.
/// </summary>
public static class ShellPlacement
{
    /// <summary>Gap between Pulse Dock and a compact window placed below it (DIPs).</summary>
    public const double DockGap = 8;

    /// <summary>Offset between compact windows that would otherwise land on the same place (DIPs).</summary>
    public const double CascadeStep = 28;

    /// <summary>
    /// Workspace → Dock: the compact shell goes where the expanded shell's header was (its top-left corner, on the same
    /// monitor), pulled entirely inside that monitor's work area once its real size is known. Never the stale compact
    /// position of another monitor.
    /// </summary>
    /// <param name="headerLeft">Header top-left X of the expanded shell at the moment of collapse (DIPs).</param>
    /// <param name="headerTop">Header top-left Y (DIPs).</param>
    /// <param name="width">Actual compact width.</param>
    /// <param name="height">Actual compact height.</param>
    /// <param name="workArea">Work area of the monitor holding the header (taskbar excluded).</param>
    public static WindowBounds CollapseTo(double headerLeft, double headerTop, double width, double height, WindowBounds workArea)
    {
        ArgumentNullException.ThrowIfNull(workArea);
        return Clamp(new WindowBounds(headerLeft, headerTop, width, height), workArea);
    }

    /// <summary>
    /// First appearance of a widget's compact window: just below Pulse Dock, left-aligned with it; cascaded when another
    /// compact window already sits there; above the Dock when below does not fit; always inside the Dock monitor's work
    /// area. Later appearances use the widget's remembered compact bounds instead.
    /// </summary>
    /// <param name="dock">Pulse Dock bounds (DIPs).</param>
    /// <param name="workArea">Work area of the Dock's monitor.</param>
    /// <param name="width">Natural width of the widget window.</param>
    /// <param name="height">Natural height of the widget window.</param>
    /// <param name="occupied">Compact windows already shown.</param>
    public static WindowBounds BelowDock(WindowBounds dock, WindowBounds workArea, double width, double height, IReadOnlyList<WindowBounds> occupied)
    {
        ArgumentNullException.ThrowIfNull(dock);
        ArgumentNullException.ThrowIfNull(workArea);
        ArgumentNullException.ThrowIfNull(occupied);
        width = Math.Min(Math.Max(width, 200), workArea.Width);
        height = Math.Min(Math.Max(height, 100), workArea.Height);
        var belowFits = dock.Top + dock.Height + DockGap + Math.Min(height, 160) <= workArea.Top + workArea.Height;
        var top = belowFits ? dock.Top + dock.Height + DockGap : dock.Top - DockGap - height;
        var candidate = Clamp(new WindowBounds(dock.Left, top, width, height), workArea);

        for (var step = 0; step < 12 && occupied.Any(o => SamePlace(o, candidate)); step++)
        {
            candidate = Clamp(new WindowBounds(candidate.Left + CascadeStep, candidate.Top + (belowFits ? CascadeStep : -CascadeStep), width, height), workArea);
        }

        return candidate;
    }

    /// <summary>Remembered compact bounds kept if still mostly on a monitor; otherwise pulled into the given work area.</summary>
    /// <param name="saved">Remembered bounds.</param>
    /// <param name="workArea">Work area of the nearest monitor (or the Dock's when the saved one is gone).</param>
    public static WindowBounds Clamp(WindowBounds saved, WindowBounds workArea)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(workArea);
        var width = Math.Min(saved.Width, workArea.Width);
        var height = Math.Min(saved.Height, workArea.Height);
        var left = Math.Clamp(saved.Left, workArea.Left, workArea.Left + workArea.Width - width);
        var top = Math.Clamp(saved.Top, workArea.Top, workArea.Top + workArea.Height - height);
        return new WindowBounds(left, top, width, height);
    }

    /// <summary>Two windows would cover each other's header (same place within a cascade step).</summary>
    private static bool SamePlace(WindowBounds a, WindowBounds b) =>
        Math.Abs(a.Left - b.Left) < CascadeStep / 2 && Math.Abs(a.Top - b.Top) < CascadeStep / 2;
}
