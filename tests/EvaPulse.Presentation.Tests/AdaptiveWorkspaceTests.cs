using EvaPulse.Core.AccessPoints;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Pulsator;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// r5.1 (BUG-03 / BUG-05 / BUG-06) — local adaptive Workspace geometry: a zone whose widgets need more height borrows it
/// only from a directly adjacent empty zone through one local boundary; every other zone rectangle and separator stays
/// exactly as it was; the saved base layout never changes and is never written with temporary geometry; collapse gives
/// the space back without drift; occupied, aligned or shared boundaries are refused (local scroll instead); hard
/// minimums use one widget's useful size, not the stacked sum. Module windows have a per-axis sizing policy.
/// </summary>
public sealed class AdaptiveWorkspaceTests
{
    private const double AreaWidth = 1000;
    private const double AreaHeight = 600;

    // Three columns: left split at y = 0.5 (AP above, empty below), empty centre, right column split at y = 0.6 (IP / IP).
    private static DockTopology ThreeColumns(bool alignedCentre = false, bool sharedBoundary = false)
    {
        var list = new List<DockSeparator>();
        if (sharedBoundary)
        {
            // One horizontal line across left and centre (welded), the left vertical split by it.
            list.Add(new DockSeparator(1, SeparatorAxis.Horizontal, 0.5, null, 2));
            list.Add(new DockSeparator(2, SeparatorAxis.Vertical, 0.66, null, null));
            list.Add(new DockSeparator(3, SeparatorAxis.Vertical, 0.33, null, 1));
            list.Add(new DockSeparator(4, SeparatorAxis.Vertical, 0.33, 1, null));
            list.Add(new DockSeparator(5, SeparatorAxis.Horizontal, 0.6, 2, null));
        }
        else
        {
            list.Add(new DockSeparator(1, SeparatorAxis.Vertical, 0.33, null, null));
            list.Add(new DockSeparator(2, SeparatorAxis.Vertical, 0.66, null, null));
            list.Add(new DockSeparator(3, SeparatorAxis.Horizontal, 0.5, null, 1));
            list.Add(new DockSeparator(4, SeparatorAxis.Horizontal, 0.6, 2, null));
            if (alignedCentre)
            {
                list.Add(new DockSeparator(5, SeparatorAxis.Horizontal, 0.5, 1, 2)); // aligned with 3 across separator 1
            }
        }

        return DockTopology.Build(list, null, null, out var reason) ?? throw new InvalidOperationException(reason);
    }

    private sealed record World(WorkspaceViewModel Workspace, AccessPointModuleViewModel Ap, List<WorkspaceLayout> Saved,
        DockZone ApZone, DockZone Below, DockZone IpTop, DockZone IpBottom, IReadOnlyList<IpInstanceViewModel> Ips);

    private static World Create(DockTopology topology, bool ipBelowAp = false)
    {
        DockZone At(double x, double y) => topology.ZoneAt(x, y)!.Value;
        var apZone = At(0.1, 0.1);
        var below = At(0.1, 0.9);
        var ipTop = At(0.9, 0.1);
        var ipBottom = At(0.9, 0.9);
        var layout = (WorkspaceLayout.Default with { Topology = topology, AccessPointZone = apZone }).Clamped();
        var ap = new AccessPointModuleViewModel(new AccessPointDirectory(Ap.Vendors()), layout, new ManualTime());
        var workspace = new WorkspaceViewModel(layout, ap, ipModules: true);
        var ipWorld = new IpWorld();
        var ips = new List<IpInstanceViewModel>();
        foreach (var (zone, adapter) in new[] { (ipTop, Adapters.EthernetId), (ipBelowAp ? below : ipBottom, Adapters.WifiId) })
        {
            var ip = ipWorld.Create(adapter);
            ips.Add(ip);
            workspace.AddIp(ip, new IpInstanceLayout(ip.InstanceId, adapter, zone, false, null, false, IpInstanceViewModel.DefaultPingTarget), save: false);
        }

        var saved = new List<WorkspaceLayout>();
        workspace.LayoutChanged += (_, l) => saved.Add(l);
        workspace.SetAreaSize(AreaWidth, AreaHeight);
        return new World(workspace, ap, saved, apZone, below, ipTop, ipBottom, ips);
    }

    private static double HeightDips(WorkspaceViewModel w, DockZone zone) => w.Topology.RectOf(zone)!.Value.Height * AreaHeight;

    private static void AssertSameRect(DockTopology a, DockTopology b, DockZone zone)
    {
        var x = a.RectOf(zone)!.Value;
        var y = b.RectOf(zone)!.Value;
        Assert.Equal(x.X, y.X, 6);
        Assert.Equal(x.Y, y.Y, 6);
        Assert.Equal(x.Width, y.Width, 6);
        Assert.Equal(x.Height, y.Height, 6);
    }

    [Fact]
    public void Opening_details_borrows_only_from_the_empty_zone_below_and_changes_nothing_else()
    {
        var w = Create(ThreeColumns());
        var baseTopology = w.Workspace.Layout.Topology;
        Assert.Null(w.Workspace.AdaptedTopology); // compact AP fits its 300 DIP zone

        w.Ap.ReportMeasuredHeights(400, 420); // Details opened

        Assert.NotNull(w.Workspace.AdaptedTopology);
        var need = 400 + WorkspaceViewModel.StackSpacing + WorkspaceViewModel.ZoneChromeHeight;
        Assert.Equal(need, HeightDips(w.Workspace, w.ApZone), 0);
        Assert.Equal((AreaHeight * 0.5) - (need - (AreaHeight * 0.5)), HeightDips(w.Workspace, w.Below), 0);
        foreach (var zone in baseTopology.Zones.Select(z => z.Zone).Where(z => z != w.ApZone && z != w.Below))
        {
            AssertSameRect(baseTopology, w.Workspace.Topology, zone); // IP column and centre untouched
        }

        var baseSegments = baseTopology.Segments().Where(s => s.Separator.Id != 3).ToList();
        Assert.Equal(baseSegments, w.Workspace.Topology.Segments().Where(s => s.Separator.Id != 3).ToList());
        Assert.Equal(baseTopology, w.Workspace.Layout.Topology); // the saved base is unchanged …
        Assert.Empty(w.Saved); // … and nothing was saved
    }

    [Fact]
    public void Closing_details_gives_the_space_back_and_repeated_toggles_never_drift()
    {
        var w = Create(ThreeColumns());
        var baseTopology = w.Workspace.Layout.Topology;
        DockTopology? first = null;
        for (var i = 0; i < 6; i++)
        {
            w.Ap.ReportMeasuredHeights(400, 420);
            first ??= w.Workspace.Topology;
            Assert.Equal(first, w.Workspace.Topology);
            w.Ap.ReportMeasuredHeights(200, 240);
            Assert.Null(w.Workspace.AdaptedTopology);
            Assert.Equal(baseTopology, w.Workspace.Topology);
        }

        Assert.Empty(w.Saved);
    }

    [Fact]
    public void Without_enough_donor_space_it_borrows_what_is_legal_and_the_rest_scrolls_locally()
    {
        var w = Create(ThreeColumns());
        w.Ap.ReportMeasuredHeights(900, 900); // more than the whole column

        Assert.Equal(WorkspaceViewModel.EmptyZoneDips, HeightDips(w.Workspace, w.Below), 0); // donor keeps its minimum
        AssertSameRect(w.Workspace.Layout.Topology, w.Workspace.Topology, w.IpTop);
        AssertSameRect(w.Workspace.Layout.Topology, w.Workspace.Topology, w.IpBottom);
    }

    [Fact]
    public void An_occupied_neighbour_is_never_a_donor()
    {
        var w = Create(ThreeColumns(), ipBelowAp: true);
        w.Ap.ReportMeasuredHeights(400, 420);

        Assert.Null(w.Workspace.AdaptedTopology); // geometry kept: the AP zone scrolls locally
    }

    [Fact]
    public void Aligned_and_shared_boundaries_are_refused()
    {
        var aligned = Create(ThreeColumns(alignedCentre: true));
        aligned.Ap.ReportMeasuredHeights(400, 420);
        Assert.Null(aligned.Workspace.AdaptedTopology);

        var shared = Create(ThreeColumns(sharedBoundary: true));
        shared.Ap.ReportMeasuredHeights(400, 420);
        Assert.Null(shared.Workspace.AdaptedTopology); // moving it would change the centre column
    }

    [Fact]
    public void Manual_edits_while_expanded_update_the_base_and_never_save_temporary_geometry()
    {
        var w = Create(ThreeColumns());
        w.Ap.ReportMeasuredHeights(400, 420);
        Assert.NotNull(w.Workspace.AdaptedTopology);

        w.Workspace.BeginResize(2); // the IP column's left separator
        Assert.Null(w.Workspace.AdaptedTopology); // a drag edits the base
        w.Workspace.PreviewResize(0.6);
        w.Workspace.EndResize(commit: true);

        var saved = Assert.Single(w.Saved);
        Assert.Equal(0.6, saved.Topology.Separators.Single(s => s.Id == 2).Position, 3);
        Assert.Equal(0.5, saved.Topology.Separators.Single(s => s.Id == 3).Position, 6); // base, not the borrowed position
        Assert.NotNull(w.Workspace.AdaptedTopology); // adaptation applied again over the new base

        w.Ap.ReportMeasuredHeights(200, 240);
        Assert.Equal(w.Workspace.Layout.Topology, w.Workspace.Topology); // collapse: the edited base, edit kept
        Assert.Equal(0.6, w.Workspace.Topology.Separators.Single(s => s.Id == 2).Position, 3);
    }

    [Fact]
    public void Stacked_widgets_need_the_tallest_useful_height_not_their_sum()
    {
        var w = Create(ThreeColumns());
        var stacked = w.Workspace.ZoneMinimumDips(w.ApZone);
        w.Workspace.Move(w.Ips[1].Id, w.ApZone);

        var both = w.Workspace.ZoneMinimumDips(w.ApZone);
        var ap = w.Ap.Metrics.MinHeight;
        var ip = w.Ips[1].Metrics.MinHeight;
        Assert.Equal(Math.Max(ap, ip) + WorkspaceViewModel.StackSpacing + WorkspaceViewModel.ZoneChromeHeight, both.Height);
        Assert.True(w.Workspace.ZoneWantedHeightDips(w.ApZone) > both.Height); // the sum stays a wish (local adaptation)
        Assert.True(stacked.Height <= both.Height);
    }

    [Fact]
    public async Task Module_windows_declare_their_sizing_per_axis()
    {
        Assert.False(new SampleModule().Sizing.StretchHeight); // default: height follows the content
        Assert.Null(new SampleModule().Sizing.MaxContentWidth);
        var ip = new IpWorld().Create(Adapters.EthernetId);
        Assert.False(ip.Sizing.StretchHeight);
        Assert.Equal(420, ip.Sizing.MaxContentWidth);

        await using var core = new EvaPulse.Core.Pulse.PulseCore(new FakeClock(), new ManualTime(), new EvaPulse.Core.Pulse.PulseCoreOptions { ManualScheduling = true });
        var pulsator = new PulsatorViewModel(Guid.NewGuid(), null, new PulsatorServices { Pulse = core, Adapters = () => [] });
        Assert.False(pulsator.Sizing.StretchHeight); // m3 (authorized): Simple is content-fit
        pulsator.PresentationMode = ModulePresentationMode.Advanced;
        Assert.True(pulsator.Sizing.StretchHeight); // Advanced: the chart uses extra height
        pulsator.Dispose();
    }
}
