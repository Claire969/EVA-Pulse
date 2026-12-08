using EvaPulse.Presentation.IpConfig;

namespace EvaPulse.Presentation.Workspace;

/// <summary>What happens at the end of a docked module drag (Phase 6.3 Drag &amp; Detach).</summary>
public enum DockedDragOutcome
{
    /// <summary>Cancelled, dropped on a zone (already moved) or released on an invalid place inside the shell.</summary>
    Nothing,

    /// <summary>Released outside the Pulse shell: the same instance opens in its own window near the release point.</summary>
    Detach,
}

/// <summary>
/// Phase 6.3: pure decisions of the drag gestures between the Dynamic Workspace and floating windows (kept out of the
/// WPF code so they are unit-tested). Nothing is committed while hovering: only the release decides.
/// </summary>
public static class ModuleDrop
{
    /// <summary>Default size of a module window opened by a drop when it has no saved window (DIPs).</summary>
    public const double DefaultWidth = 340;

    public const double DefaultHeight = 320;

    /// <summary>End of a docked module drag (grip handle).</summary>
    /// <param name="cancelled">Escape, or the drag was abandoned.</param>
    /// <param name="droppedOnZone">A workspace zone accepted the drop (the move is already done).</param>
    /// <param name="releasedInsideShell">The release point is inside the Pulse shell window (toolbar, header, gap…).</param>
    public static DockedDragOutcome Decide(bool cancelled, bool droppedOnZone, bool releasedInsideShell) =>
        cancelled || droppedOnZone || releasedInsideShell ? DockedDragOutcome.Nothing : DockedDragOutcome.Detach;

    /// <summary>
    /// Window bounds for a module detached by a drop: its saved size (or the default) with the header under the release
    /// point, pulled entirely inside the work area of the monitor that holds the point. The saved position is replaced;
    /// the size and pin are kept.
    /// </summary>
    /// <param name="x">Release point X (DIPs).</param>
    /// <param name="y">Release point Y (DIPs).</param>
    /// <param name="saved">The module's last window, or null.</param>
    /// <param name="workArea">Work area of the destination monitor (DIPs).</param>
    public static WindowBounds PlaceNear(double x, double y, WindowBounds? saved, WindowBounds workArea)
    {
        var width = Math.Clamp(saved?.Width ?? DefaultWidth, 200, Math.Max(200, workArea.Width));
        var height = Math.Clamp(saved?.Height ?? DefaultHeight, 100, Math.Max(100, workArea.Height));
        var left = x - 24; // grip under the pointer
        var top = y - 12;
        left = Math.Clamp(left, workArea.Left, Math.Max(workArea.Left, workArea.Left + workArea.Width - width));
        top = Math.Clamp(top, workArea.Top, Math.Max(workArea.Top, workArea.Top + workArea.Height - height));
        return new WindowBounds(left, top, width, height);
    }

    /// <summary>
    /// End of a floating window move started from its grip: docks into the zone under the release point, unless the
    /// move was cancelled (Escape restores the window's position) or no visible workspace zone is there.
    /// </summary>
    /// <param name="zone">Zone under the release point (null: none, workspace hidden or collapsed).</param>
    /// <param name="windowMoved">The window actually moved (false after Escape).</param>
    public static bool ShouldDock(DockZone? zone, bool windowMoved) => windowMoved && zone is { IsValid: true };
}
