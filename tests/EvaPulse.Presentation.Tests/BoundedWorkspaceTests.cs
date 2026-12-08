using EvaPulse.Core.AccessPoints;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// r5.4 addendum — the Workspace is a finite space: modules adapt to their zone (local borrowing from an adjacent empty
/// zone on either axis, else scrolling inside the zone); no zone ever leaves the viewport; unrelated geometry, the saved
/// base layout and its ids never change because of content, resizes or monitor changes.
/// </summary>
public sealed class BoundedWorkspaceTests
{
    private sealed record World(WorkspaceViewModel Workspace, AccessPointModuleViewModel Ap, List<WorkspaceLayout> Saved, IpInstanceViewModel Ip);

    private static DockTopology Build(params DockSeparator[] separators) =>
        DockTopology.Build(separators, null, null, out var reason) ?? throw new InvalidOperationException(reason);

    // A narrow left column (15 %) beside a wide right one: an IP Navigator (≥ 300 DIPs) cannot fit 150 DIPs.
    private static DockTopology NarrowLeft() => Build(new DockSeparator(1, SeparatorAxis.Vertical, 0.15, null, null));

    private static World Create(DockTopology topology, DockZone ipZone, DockZone apZone, bool apOpen, double width = 1000, double height = 600)
    {
        var layout = (WorkspaceLayout.Default with { Topology = topology, AccessPointZone = apZone, AccessPointVisible = apOpen }).Clamped();
        var ap = new AccessPointModuleViewModel(new AccessPointDirectory(Ap.Vendors()), layout, new ManualTime());
        var workspace = new WorkspaceViewModel(layout, ap, ipModules: true);
        var ip = new IpWorld().Create(Adapters.EthernetId);
        workspace.AddIp(ip, new IpInstanceLayout(ip.InstanceId, Adapters.EthernetId, ipZone, false, null, false, IpInstanceViewModel.DefaultPingTarget), save: false);
        var saved = new List<WorkspaceLayout>();
        workspace.LayoutChanged += (_, l) => saved.Add(l);
        workspace.SetAreaSize(width, height);
        return new World(workspace, ap, saved, ip);
    }

    private static void AssertInsideViewport(DockTopology topology)
    {
        foreach (var zone in topology.Zones)
        {
            Assert.InRange(zone.Rect.X, -1e-9, 1);
            Assert.InRange(zone.Rect.Y, -1e-9, 1);
            Assert.InRange(zone.Rect.X + zone.Rect.Width, 0, 1 + 1e-9);
            Assert.InRange(zone.Rect.Y + zone.Rect.Height, 0, 1 + 1e-9);
        }
    }

    [Fact]
    public void An_oversized_module_in_a_narrow_zone_borrows_width_from_the_empty_neighbour_only()
    {
        var topology = NarrowLeft();
        var left = topology.ZoneAt(0.05, 0.5)!.Value;
        var right = topology.ZoneAt(0.9, 0.5)!.Value;
        var w = Create(topology, left, right, apOpen: false);

        var shown = w.Workspace.Topology;
        Assert.NotNull(w.Workspace.AdaptedTopology);
        var need = (w.Ip.Metrics.MinWidth + WorkspaceViewModel.ZoneChromeWidth) / 1000;
        Assert.Equal(need, shown.RectOf(left)!.Value.Width, 3); // the zone gets what its module needs …
        Assert.Equal(1 - need, shown.RectOf(right)!.Value.Width, 3); // … from the empty zone beside it
        AssertInsideViewport(shown); // never beyond the viewport
        Assert.Empty(w.Workspace.ConstrainedZones);
        Assert.Equal(topology, w.Workspace.Layout.Topology); // the base is unchanged and nothing is saved
        Assert.Empty(w.Saved);
        Assert.Equal(w.Ip.Metrics.MinWidth, w.Workspace.Zones.Single(z => z.Zone == left).ContentMinWidth);
    }

    [Fact]
    public void Without_an_empty_donor_the_module_scrolls_inside_its_zone_and_nothing_moves()
    {
        var topology = NarrowLeft();
        var left = topology.ZoneAt(0.05, 0.5)!.Value;
        var right = topology.ZoneAt(0.9, 0.5)!.Value;
        var w = Create(topology, left, right, apOpen: true); // WiFi Comms occupies the neighbour

        Assert.Null(w.Workspace.AdaptedTopology);
        Assert.Equal(topology, w.Workspace.Topology);
        Assert.Contains(left, w.Workspace.ConstrainedZones); // local scrolling, explicit note
        Assert.True(w.Workspace.IsOverflowing);
        AssertInsideViewport(w.Workspace.Topology);
    }

    [Fact]
    public void Welded_boundaries_are_never_moved_across()
    {
        // One horizontal line; the narrow left split continues straight through it (aligned junction).
        var topology = Build(
            new DockSeparator(1, SeparatorAxis.Horizontal, 0.5, null, null),
            new DockSeparator(2, SeparatorAxis.Vertical, 0.15, null, 1),
            new DockSeparator(3, SeparatorAxis.Vertical, 0.15, 1, null));
        var topLeft = topology.ZoneAt(0.05, 0.25)!.Value;
        var w = Create(topology, topLeft, topology.ZoneAt(0.9, 0.9)!.Value, apOpen: false);

        Assert.Null(w.Workspace.AdaptedTopology);
        Assert.Contains(topLeft, w.Workspace.ConstrainedZones);
        AssertInsideViewport(w.Workspace.Topology);
    }

    [Fact]
    public void Resizes_and_monitor_changes_reproject_from_the_base_without_drift()
    {
        var topology = NarrowLeft();
        var left = topology.ZoneAt(0.05, 0.5)!.Value;
        var w = Create(topology, left, topology.ZoneAt(0.9, 0.5)!.Value, apOpen: false, width: 3840, height: 2100);
        Assert.Null(w.Workspace.AdaptedTopology); // 15 % of a large monitor is enough
        var large = w.Workspace.Topology;

        foreach (var (width, height) in new[] { (1280.0, 720.0), (800.0, 500.0), (3840.0, 2100.0), (1024.0, 640.0), (3840.0, 2100.0) })
        {
            w.Workspace.SetAreaSize(width, height);
            AssertInsideViewport(w.Workspace.Topology);
        }

        Assert.Equal(large, w.Workspace.Topology); // back on the large monitor: exactly the base again
        Assert.Equal(topology, w.Workspace.Layout.Topology);
        Assert.Empty(w.Saved);
    }

    [Fact]
    public void A_previously_oversized_saved_layout_loads_bounded_and_its_separators_can_be_moved_again()
    {
        // A layout saved while the old canvas had grown: a 6 % zone holding an IP Navigator.
        var topology = Build(new DockSeparator(1, SeparatorAxis.Vertical, 0.06, null, null), new DockSeparator(2, SeparatorAxis.Vertical, 0.5, null, null));
        var left = topology.ZoneAt(0.03, 0.5)!.Value;
        var middle = topology.ZoneAt(0.3, 0.5)!.Value;
        var w = Create(topology, left, topology.ZoneAt(0.9, 0.5)!.Value, apOpen: true);

        AssertInsideViewport(w.Workspace.Topology);
        Assert.NotNull(w.Workspace.AdaptedTopology); // the empty middle zone lends width
        Assert.Equal(topology, w.Workspace.Layout.Topology);

        // Recovery without a reset: the user widens the zone with its separator (edit applies to the base).
        w.Workspace.IsEditingLayout = true;
        w.Workspace.BeginResize(1);
        w.Workspace.PreviewResize(0.4);
        w.Workspace.EndResize(commit: true);
        w.Workspace.IsEditingLayout = false;
        Assert.Equal(0.4, w.Workspace.Layout.Topology.RectOf(left)!.Value.Width, 3);
        Assert.Contains(w.Workspace.Layout.IpInstances, i => i.InstanceId == w.Ip.InstanceId); // nothing lost or detached
        AssertInsideViewport(w.Workspace.Topology);
        _ = middle;
    }
}
