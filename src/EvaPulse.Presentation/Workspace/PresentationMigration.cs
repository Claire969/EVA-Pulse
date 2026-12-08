using EvaPulse.Presentation.IpConfig;

namespace EvaPulse.Presentation.Workspace;

/// <summary>
/// Phase 6.3.2-a1 — merges the two presentation memories of Phase 6.3.2 (the Workspace memory in the "workspace"
/// section and the separate compact memory in the "desktop" section) into the single presentation of each widget.
/// Pure and deterministic; the application backs the settings file up, then saves the result once.
/// </summary>
/// <remarks>
/// Precedence, per widget (Access Point, every open IP instance; closed IP placements only take fallback bounds):
/// <list type="number">
/// <item>The memory of the mode the shell was last saved in is what the user last saw: it wins.
/// Expanded last → the Workspace memory as it is (docked, or detached at its bounds).
/// Compact last → a widget shown in its compact window stays a shown window at those bounds (minimised kept): a
/// detached widget remains detached; a docked one becomes a recalled window of its Workspace-assigned widget (its zone
/// is kept). A widget not shown in compact: docked stays docked; detached stays detached but hidden (no window appears
/// that was not on screen).</item>
/// <item>Bounds: the displayed memory's bounds, else the other memory's (never invented).</item>
/// <item>Zones, topology, order, pins, ping targets and options are never changed.</item>
/// </list>
/// The start-up policy (Restore previous session / saved layout) is applied afterwards, as for any layout.
/// </remarks>
public static class PresentationMigration
{
    /// <summary>True when the desktop section still holds a Phase 6.3.2 compact memory.</summary>
    public static bool IsNeeded(DesktopLayout desktop)
    {
        ArgumentNullException.ThrowIfNull(desktop);
        return desktop.Compact.Count > 0;
    }

    /// <summary>The unified layout and the desktop without its compact memory (unchanged when nothing to migrate).</summary>
    public static (WorkspaceLayout Layout, DesktopLayout Desktop) Migrate(WorkspaceLayout layout, DesktopLayout desktop)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(desktop);
        if (!IsNeeded(desktop))
        {
            return (layout, desktop);
        }

        var compactLast = !desktop.WorkspaceVisible;
        CompactPresentation? Of(string key) => desktop.Compact.TryGetValue(key, out var c) ? c : null;

        // Access Point (identity "accessPoint").
        var ap = Of(WorkspaceLayout.AccessPointModuleId);
        var next = layout;
        if (layout.AccessPointVisible)
        {
            var (floating, recalled, hidden, minimized, bounds) = Merge(layout.AccessPointFloating, layout.AccessPointBounds, ap, compactLast);
            next = next with
            {
                AccessPointFloating = floating,
                AccessPointRecalled = recalled,
                AccessPointHidden = hidden,
                AccessPointMinimized = minimized,
                AccessPointBounds = bounds,
            };
        }
        else
        {
            next = next with { AccessPointBounds = layout.AccessPointBounds ?? ap?.Bounds };
        }

        // IP instances (identity "ip:" + interface).
        var open = layout.IpInstances.Select(i =>
        {
            var (floating, recalled, hidden, minimized, bounds) = Merge(i.Floating, i.Bounds, Of(DesktopLayout.IpKey(i.AdapterId)), compactLast);
            return i with { Floating = floating, Recalled = recalled, Hidden = hidden, Minimized = minimized, Bounds = bounds };
        });
        var closed = layout.ClosedIpInstances.Select(i => i with { Bounds = i.Bounds ?? Of(DesktopLayout.IpKey(i.AdapterId))?.Bounds });
        next = next with { IpInstances = new IpInstanceList(open), ClosedIpInstances = new IpInstanceList(closed) };

        return (next, desktop with { Compact = new Dictionary<string, CompactPresentation>() });
    }

    private static (bool Floating, bool Recalled, bool Hidden, bool Minimized, WindowBounds? Bounds) Merge(
        bool detached, WindowBounds? workspaceBounds, CompactPresentation? compact, bool compactLast)
    {
        if (!compactLast)
        {
            return (detached, false, false, false, workspaceBounds ?? compact?.Bounds); // expanded last: Workspace memory
        }

        if (compact is { Visible: true } shown)
        {
            // Shown in compact: the same window stays shown (detached, or recalled for a Workspace-assigned widget).
            return (true, !detached, false, shown.Minimized, shown.Bounds ?? workspaceBounds);
        }

        // Not on screen in compact: no window appears. A detached widget keeps its hosting, hidden.
        return detached
            ? (true, false, true, false, workspaceBounds ?? compact?.Bounds)
            : (false, false, false, false, workspaceBounds ?? compact?.Bounds);
    }
}
