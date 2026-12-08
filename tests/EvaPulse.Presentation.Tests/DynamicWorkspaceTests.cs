using System.Text.Json.Nodes;
using EvaPulse.Core.AccessPoints;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>Phase 6.3 — Dynamic Workspace geometry (<see cref="DockTopology"/>): cuts, spans, limits, resize, removal, JSON.</summary>
public sealed class DockTopologyTests
{
    private const double Tol = 0.02;

    private static DockTopology Classic => DockTopology.Default; // horizontal at 0.7 (id 1), vertical at 0.5 in the top row (id 2)

    private static DockTopology Draw(DockTopology t, double x1, double y1, double x2, double y2)
    {
        var candidate = t.Draw(x1, y1, x2, y2, Tol, Tol);
        Assert.NotNull(candidate);
        Assert.True(candidate.IsValid, candidate.Reason);
        return candidate.Result!;
    }

    [Fact]
    public void Default_is_the_former_fixed_layout_with_its_zone_ids()
    {
        Assert.Equal(new[] { DockZone.Left, DockZone.Right, DockZone.Bottom }, Classic.Zones.Select(z => z.Zone));
        Assert.Equal(new ZoneRect(0, 0, 0.5, 0.7), Classic.RectOf(DockZone.Left));
        Assert.Equal(2, Classic.Separators.Count);
    }

    [Fact]
    public void Edge_to_edge_cut_crosses_existing_separators_over_the_whole_workspace()
    {
        var t = Draw(Classic, 0.25, 0.0, 0.25, 1.0);

        Assert.Equal(5, t.Zones.Count);
        var cut = t.Separators.Single(s => s.Id == 3);
        Assert.Null(cut.Start);
        Assert.Null(cut.End); // full height: crosses the horizontal separator (cross / T junctions)
        Assert.Equal(0.25, t.RectOf(DockZone.Left)!.Value.Width, 4); // "left" keeps its id on its larger part
        Assert.Contains(t.Zones, z => z.Rect == new ZoneRect(0, 0.7, 0.25, 0.3));
    }

    [Fact]
    public void Partial_cut_only_divides_the_intended_region()
    {
        // From the top edge down to the horizontal separator, inside the right zone.
        var t = Draw(Classic, 0.75, 0.01, 0.75, 0.69);

        Assert.Equal(4, t.Zones.Count);
        var cut = t.Separators.Single(s => s.Id == 3);
        Assert.Null(cut.Start);
        Assert.Equal(1, cut.End); // ends on separator 1, not extended to the bottom edge
        Assert.Equal(new ZoneRect(0, 0.7, 1, 0.3), t.RectOf(DockZone.Bottom)); // bottom untouched
    }

    [Fact]
    public void Separator_to_separator_cut_and_t_junctions_are_supported()
    {
        // In the left zone: from the left edge to the vertical separator 2.
        var t = Draw(Classic, 0.0, 0.35, 0.5, 0.35);

        Assert.Equal(4, t.Zones.Count);
        Assert.Equal(2, t.Separators.Single(s => s.Id == 3).End);
        Assert.Equal(new ZoneRect(0.5, 0, 0.5, 0.7), t.RectOf(DockZone.Right)); // right zone untouched
    }

    [Fact]
    public void A_stroke_whose_end_is_not_on_a_boundary_is_invalid_and_never_extended()
    {
        var candidate = Classic.Draw(0.2, 0.35, 0.4, 0.35, Tol, Tol);

        Assert.NotNull(candidate);
        Assert.False(candidate.IsValid);
        Assert.Contains("edge or on an existing separator", candidate.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Too_short_drags_are_not_strokes_yet()
    {
        Assert.Null(Classic.Draw(0.2, 0.2, 0.21, 0.205, Tol, Tol));
    }

    /// <summary>Full-height verticals at the given X and full-width horizontals at the given Y (ids 1, 2, …).</summary>
    internal static DockTopology Grid(double[] xs, double[] ys)
    {
        var list = new JsonArray();
        var id = 1;
        foreach (var x in xs)
        {
            list.Add(new JsonObject { ["id"] = id++, ["axis"] = "vertical", ["position"] = x });
        }

        foreach (var y in ys)
        {
            list.Add(new JsonObject { ["id"] = id++, ["axis"] = "horizontal", ["position"] = y });
        }

        return DockTopology.FromJson(new JsonObject { ["version"] = 1, ["separators"] = list })!;
    }

    [Fact]
    public void A_crossing_that_exceeds_the_zone_budget_is_invalid_not_truncated()
    {
        // Phase 6.3.1 capacity 32 zones: 9 columns × 3 rows = 27; one more full-width cut would make 36.
        var grid = Grid([0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8], [0.25, 0.5]);
        Assert.Equal(27, grid.Zones.Count);

        var candidate = grid.Draw(0.0, 0.75, 1.0, 0.75, Tol, Tol);

        Assert.NotNull(candidate);
        Assert.False(candidate.IsValid);
        Assert.Contains("36 zones", candidate.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void At_most_sixteen_separators_and_thirty_two_zones()
    {
        var xs = Enumerable.Range(1, 15).Select(i => i / 16.0).ToArray();
        var full = Grid(xs, [0.5]);

        Assert.Equal(DockTopology.MaxSeparators, full.Separators.Count);
        Assert.Equal(DockTopology.MaxZones, full.Zones.Count);
        var candidate = full.Draw(0.0, 0.25, 1.0, 0.25, Tol, Tol);
        Assert.False(candidate!.IsValid);
        Assert.Contains("At most 16 separators", candidate.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Zones_below_the_minimum_size_are_refused()
    {
        var candidate = Classic.Draw(0.0, 0.71, 1.0, 0.71, Tol, Tol); // 1 % from the horizontal separator

        Assert.False(candidate!.IsValid);
    }

    [Fact]
    public void Oversized_saved_input_is_rejected_before_validation()
    {
        var list = new JsonArray();
        for (var i = 1; i <= 65; i++)
        {
            list.Add(new JsonObject { ["id"] = i, ["axis"] = "vertical", ["position"] = 0.5 });
        }

        Assert.Null(DockTopology.FromJson(new JsonObject { ["version"] = 1, ["separators"] = list }));
    }

    [Fact]
    public void Resizing_moves_connected_ends_and_stops_at_the_minimum()
    {
        var t = Draw(Classic, 0.75, 0.0, 0.75, 0.7); // ends on separator 1

        var moved = t.Move(1, 0.5);
        var segment = moved.Segments().Single(s => s.Separator.Id == 3);
        Assert.Equal(0.5, segment.End, 4); // the attached end followed: no gap, no overlap

        var clamped = t.Move(1, 0.99);
        Assert.All(clamped.Zones, z => Assert.True(z.Rect.Height >= DockTopology.MinimumZoneShare - 1e-6));
        Assert.Same(t, t.Move(42, 0.5)); // unknown separator: unchanged
    }

    [Fact]
    public void Removal_merges_zones_or_explains_why_it_cannot()
    {
        Assert.Null(Classic.Remove(1, out var reason)); // separator 2 ends on it
        Assert.Contains("remove that separator first", reason, StringComparison.Ordinal);

        var merged = Classic.Remove(2, out reason);
        Assert.NotNull(merged);
        Assert.Null(reason);
        Assert.Equal(2, merged.Zones.Count);
        Assert.Equal(new ZoneRect(0, 0, 1, 0.7), merged.Zones[0].Rect);
    }

    [Fact]
    public void Merged_zones_map_to_the_zone_covering_most_of_them()
    {
        var merged = Classic.Remove(2, out _)!;
        var kept = merged.Zones[0].Zone;

        Assert.Equal(kept, merged.MapFrom(Classic, DockZone.Left));
        Assert.Equal(kept, merged.MapFrom(Classic, DockZone.Right));
        Assert.Equal(DockZone.Bottom, merged.MapFrom(Classic, DockZone.Bottom));
    }

    [Fact]
    public void Topology_round_trips_through_json_with_its_zone_ids()
    {
        var t = Draw(Draw(Classic, 0.75, 0.0, 0.75, 0.7), 0.0, 0.85, 1.0, 0.85); // T junction + full-width cut: 5 zones

        var restored = DockTopology.FromJson(JsonNode.Parse(t.ToJson().ToJsonString()));

        Assert.Equal(t, restored);
    }

    [Theory]
    [InlineData("""{ "version": 2, "separators": [] }""")]
    [InlineData("""{ "version": 1, "separators": [ { "id": 1, "axis": "diagonal", "position": 0.5 } ] }""")]
    [InlineData("""{ "version": 1, "separators": [ { "id": 1, "axis": "vertical", "position": 0.5, "start": 9 } ] }""")]
    [InlineData("""{ "version": 1, "separators": [ { "id": 1, "axis": "vertical", "position": 0.005 } ] }""")]
    [InlineData("""[ 1, 2 ]""")]
    public void Invalid_saved_topologies_are_rejected(string json)
    {
        Assert.Null(DockTopology.FromJson(JsonNode.Parse(json)));
    }

    [Fact]
    public void Cycles_of_anchors_are_rejected()
    {
        var json = """
            { "version": 1, "separators": [
              { "id": 1, "axis": "horizontal", "position": 0.5, "start": null, "end": 2 },
              { "id": 2, "axis": "vertical", "position": 0.5, "start": null, "end": 1 } ] }
            """;
        Assert.Null(DockTopology.FromJson(JsonNode.Parse(json)));
    }
}

/// <summary>Phase 6.3 — Edit layout in the workspace view model: tools, transactions, undo, reset, module identity.</summary>
public sealed class DynamicWorkspaceEditTests
{
    private static (WorkspaceViewModel Workspace, AccessPointModuleViewModel Module, List<WorkspaceLayout> Saved) Create(WorkspaceLayout? layout = null)
    {
        layout ??= WorkspaceLayout.Default;
        var module = new AccessPointModuleViewModel(new AccessPointDirectory(Ap.Vendors()), layout, new ManualTime());
        var workspace = new WorkspaceViewModel(layout, module);
        var saved = new List<WorkspaceLayout>();
        workspace.LayoutChanged += (_, l) => saved.Add(l);
        return (workspace, module, saved);
    }

    [Fact]
    public void Preview_never_changes_the_layout_and_an_invalid_release_commits_nothing()
    {
        var (workspace, _, saved) = Create();
        workspace.IsEditingLayout = true;
        workspace.Tool = LayoutTool.Draw;

        var preview = workspace.PreviewDraw(0.2, 0.35, 0.4, 0.35, 0.02, 0.02);
        Assert.False(preview!.IsValid);
        Assert.Equal(3, workspace.Zones.Count);

        Assert.False(workspace.CommitDraw(0.2, 0.35, 0.4, 0.35, 0.02, 0.02));
        Assert.Empty(saved);
        Assert.StartsWith("Not added:", workspace.LayoutMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Drawing_requires_the_pencil_in_edit_mode()
    {
        var (workspace, _, saved) = Create();

        Assert.Null(workspace.PreviewDraw(0.25, 0, 0.25, 1, 0.02, 0.02));
        Assert.False(workspace.CommitDraw(0.25, 0, 0.25, 1, 0.02, 0.02));
        Assert.Empty(saved);
    }

    [Fact]
    public void A_drawn_cut_is_saved_and_modules_keep_their_identity_and_zone()
    {
        var (workspace, module, saved) = Create();
        workspace.IsEditingLayout = true;
        workspace.Tool = LayoutTool.Draw;

        Assert.True(workspace.CommitDraw(0.25, 0.0, 0.25, 1.0, 0.02, 0.02));

        Assert.Equal(5, workspace.Zones.Count);
        Assert.Same(module, Assert.Single(workspace.LeftModules)); // same instance, still in "left"
        Assert.Equal(5, Assert.Single(saved).Topology.Zones.Count);
        Assert.Equal(5, module.ZoneChoices.Count);
        Assert.Contains("3 / 16 separators", workspace.CapacityText, StringComparison.Ordinal);
    }

    [Fact]
    public void Removing_a_separator_merges_stacks_in_order_without_closing_anything()
    {
        var (workspace, module, _) = Create(WorkspaceLayout.Default with { AccessPointZone = DockZone.Right });
        workspace.IsEditingLayout = true;

        Assert.True(workspace.RemoveSeparator(2));

        Assert.Equal(2, workspace.Zones.Count);
        Assert.Same(module, workspace.Zones[0].Modules.Single());
        Assert.True(workspace.Layout.AccessPointVisible);
    }

    [Fact]
    public void An_impossible_removal_changes_nothing_and_says_why()
    {
        var (workspace, _, saved) = Create();
        workspace.IsEditingLayout = true;

        Assert.False(workspace.RemoveSeparator(1));
        Assert.Empty(saved);
        Assert.StartsWith("Cannot remove this separator", workspace.LayoutMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Undo_restores_the_zones_only_and_keeps_later_module_moves()
    {
        var (workspace, module, _) = Create();
        workspace.IsEditingLayout = true;
        workspace.Tool = LayoutTool.Draw;
        workspace.CommitDraw(0.25, 0.0, 0.25, 1.0, 0.02, 0.02);
        var newZone = workspace.Zones.Single(z => z.Rect == new ZoneRect(0, 0.7, 0.25, 0.3)).Zone;
        workspace.Move(module.Id, newZone);

        workspace.UndoLayout();

        Assert.Equal(DockTopology.Default, workspace.Layout.Topology);
        Assert.Same(module, Assert.Single(workspace.BottomModules)); // its zone is gone: moved to the zone covering it
        Assert.True(workspace.Layout.AccessPointVisible);
        Assert.Equal(0, workspace.UndoCount);
    }

    [Fact]
    public void Undo_history_is_bounded_and_cleared_when_leaving_edit_mode()
    {
        var (workspace, _, _) = Create();
        workspace.IsEditingLayout = true;
        for (var i = 0; i < DockTopology.UndoLimit + 5; i++)
        {
            workspace.NudgeSeparator(2, i % 2 == 0 ? 0.05 : -0.05);
        }

        Assert.Equal(DockTopology.UndoLimit, workspace.UndoCount);

        workspace.IsEditingLayout = false;
        Assert.Equal(0, workspace.UndoCount);
    }

    [Fact]
    public void Cancelled_resize_changes_nothing_and_saves_nothing()
    {
        // Phase 6.3.1 (superseded): the drag moves a ghost only; zones change at the release.
        var (workspace, _, saved) = Create();
        workspace.BeginResize(2);
        workspace.PreviewResize(0.3);
        Assert.Equal(0.3, workspace.Ghost!.Position, 3);
        Assert.Equal(0.5, workspace.Zones.Single(z => z.Zone == DockZone.Left).Width, 3); // not moved yet

        workspace.EndResize(commit: false); // Escape or lost capture

        Assert.Null(workspace.Ghost);
        Assert.Equal(0.5, workspace.Zones.Single(z => z.Zone == DockZone.Left).Width, 3);
        Assert.Empty(saved);
    }

    [Fact]
    public void Reset_asks_first_and_a_no_changes_nothing()
    {
        var (workspace, _, saved) = Create(WorkspaceLayout.Default with { Topology = DockTopology.Classic(0.3, 0.5) });
        string? question = null;
        workspace.Confirm = q => { question = q; return false; };

        Assert.False(workspace.ResetLayout());

        Assert.NotNull(question);
        Assert.Empty(saved);
        Assert.Equal(DockTopology.Classic(0.3, 0.5), workspace.Layout.Topology);
    }

    [Fact]
    public void Split_zone_is_the_keyboard_alternative_to_drawing()
    {
        var (workspace, _, _) = Create();
        workspace.IsEditingLayout = true;

        Assert.True(workspace.SplitZone(DockZone.Bottom, SeparatorAxis.Vertical));

        Assert.Equal(4, workspace.Zones.Count);
        Assert.Equal(0.5, workspace.Layout.Topology.RectOf(DockZone.Bottom)!.Value.Width, 4);
    }

    [Fact]
    public void Unknown_module_zones_fall_back_to_an_existing_zone()
    {
        var json = JsonNode.Parse("""
            { "version": 2,
              "topology": { "version": 1, "separators": [ { "id": 1, "axis": "vertical", "position": 0.5 } ],
                            "zones": [ { "id": "zone-1", "x": 0, "y": 0, "width": 0.5, "height": 1 },
                                       { "id": "zone-2", "x": 0.5, "y": 0, "width": 0.5, "height": 1 } ] },
              "modules": [ { "id": "accessPoint", "zone": "bottom" } ] }
            """);
        var warnings = new List<string>();

        var layout = WorkspaceLayout.FromJson(json, warnings);

        Assert.Equal(new DockZone("zone-1"), layout.AccessPointZone);
        Assert.Single(warnings);
    }

    [Fact]
    public void A_corrupt_topology_falls_back_to_the_default_zones_and_keeps_the_modules()
    {
        var json = JsonNode.Parse("""
            { "version": 2, "topology": { "version": 1, "separators": "broken" },
              "modules": [ { "id": "accessPoint", "zone": "right", "style": "gauge" },
                           { "id": "ipConfiguration", "instance": "4f9c1a52-31a8-4a65-9a3b-0c1d2e3f4a5b", "zone": "zone-7", "pingTarget": "9.9.9.9" } ] }
            """);
        var warnings = new List<string>();

        var layout = WorkspaceLayout.FromJson(json, warnings);

        Assert.Equal(DockTopology.Default, layout.Topology);
        Assert.Equal(DockZone.Right, layout.AccessPointZone);
        Assert.Equal(SignalStyle.Gauge, layout.AccessPointStyle);
        Assert.Equal(DockZone.Right, Assert.Single(layout.IpInstances).Zone);
        Assert.NotEmpty(warnings);
    }
}

/// <summary>Phase 6.3 — drag &amp; detach / redock decisions (no WPF).</summary>
public sealed class ModuleDropTests
{
    [Theory]
    [InlineData(true, false, false, DockedDragOutcome.Nothing)]  // Escape
    [InlineData(false, true, false, DockedDragOutcome.Nothing)]  // dropped on a zone (moved)
    [InlineData(false, false, true, DockedDragOutcome.Nothing)]  // toolbar / header / gap of the shell
    [InlineData(false, false, false, DockedDragOutcome.Detach)]  // released outside the shell
    public void Only_a_release_outside_the_shell_detaches(bool cancelled, bool onZone, bool insideShell, DockedDragOutcome expected)
    {
        Assert.Equal(expected, ModuleDrop.Decide(cancelled, onZone, insideShell));
    }

    [Fact]
    public void Detached_window_keeps_its_size_and_is_clamped_to_the_destination_work_area()
    {
        var area = new WindowBounds(-1920, 0, 1920, 1040); // monitor on the left (negative coordinates)

        var b = ModuleDrop.PlaceNear(-10, 1030, new WindowBounds(100, 100, 360, 420), area);

        Assert.Equal(360, b.Width);
        Assert.Equal(420, b.Height);
        Assert.True(b.Left >= area.Left && b.Left + b.Width <= area.Left + area.Width);
        Assert.True(b.Top >= area.Top && b.Top + b.Height <= area.Top + area.Height);
    }

    [Fact]
    public void Detached_window_without_saved_size_gets_the_default_near_the_point()
    {
        var b = ModuleDrop.PlaceNear(500, 300, null, new WindowBounds(0, 0, 1920, 1040));

        Assert.Equal(new WindowBounds(476, 288, ModuleDrop.DefaultWidth, ModuleDrop.DefaultHeight), b);
    }

    [Fact]
    public void Floating_windows_dock_only_when_moved_and_released_over_a_zone()
    {
        Assert.True(ModuleDrop.ShouldDock(DockZone.Right, windowMoved: true));
        Assert.False(ModuleDrop.ShouldDock(DockZone.Right, windowMoved: false)); // Escape restored the position
        Assert.False(ModuleDrop.ShouldDock(null, windowMoved: true));            // normal move elsewhere
    }
}

/// <summary>Phase 6.3.1 — stable constrained resizing, content-aware limits, Auto Fit, magnetic merge.</summary>
public sealed class SmartWorkspaceTests
{
    private const double Tol = 0.02;

    private static (WorkspaceViewModel Workspace, AccessPointModuleViewModel Module, List<WorkspaceLayout> Saved) Create(WorkspaceLayout? layout = null)
    {
        layout ??= WorkspaceLayout.Default;
        var module = new AccessPointModuleViewModel(new AccessPointDirectory(Ap.Vendors()), layout, new ManualTime());
        var workspace = new WorkspaceViewModel(layout, module, ipModules: true);
        var saved = new List<WorkspaceLayout>();
        workspace.LayoutChanged += (_, l) => saved.Add(l);
        return (workspace, module, saved);
    }

    private static void Drag(WorkspaceViewModel workspace, int separatorId, params double[] moves)
    {
        workspace.BeginResize(separatorId);
        foreach (var position in moves)
        {
            workspace.PreviewResize(position);
        }

        workspace.EndResize(commit: true);
    }

    // ----- Root cause: identity during extreme resizes ------------------------------------------------------------

    [Fact]
    public void Root_cause_extreme_resize_keeps_every_zone_id_in_the_geometry()
    {
        // Before 6.3.1 ids were matched by overlap: a zone shrinking to almost nothing lost its id to the neighbour
        // that grew over its former area, and its widgets followed the id. Ids are now structural.
        var t = DockTopology.Default;

        var squeezed = t.Move(2, 0.0);
        var stretched = t.Move(2, 1.0);

        Assert.Equal(new[] { DockZone.Left, DockZone.Right, DockZone.Bottom }, squeezed.Zones.Select(z => z.Zone));
        Assert.Equal(new[] { DockZone.Left, DockZone.Right, DockZone.Bottom }, stretched.Zones.Select(z => z.Zone));
        Assert.True(squeezed.RectOf(DockZone.Left)!.Value.Width < 0.05);
        Assert.True(stretched.RectOf(DockZone.Right)!.Value.Width < 0.05);
    }

    [Fact]
    public void Rapid_extreme_drags_never_move_close_or_recreate_widgets()
    {
        var (workspace, module, saved) = Create(WorkspaceLayout.Default with { AccessPointZone = DockZone.Right });
        var zonesBefore = workspace.Zones.ToList();

        Drag(workspace, 2, 0.9, 0.0, 1.0, 0.01, 0.99, 0.0);
        Drag(workspace, 1, 0.0, 1.0, 0.02);

        Assert.Same(module, Assert.Single(workspace.RightModules));
        Assert.Equal(DockZone.Right, workspace.Layout.AccessPointZone);
        Assert.True(workspace.Layout.AccessPointVisible);
        Assert.False(module.IsFloating);
        Assert.Equal(zonesBefore, workspace.Zones.ToList()); // same zone objects (no host rebuilt), same order
        Assert.Equal(2, saved.Count); // one save per release, none on pointer moves
    }

    [Fact]
    public void A_drag_shows_a_ghost_clamped_to_the_legal_range_and_flags_the_block()
    {
        var (workspace, _, saved) = Create();
        workspace.BeginResize(2);

        workspace.PreviewResize(-0.5);
        Assert.True(workspace.Ghost!.Blocked);
        Assert.True(workspace.Ghost.Position >= DockTopology.MinimumZoneShare - 1e-4);

        workspace.PreviewResize(0.4);
        Assert.False(workspace.Ghost!.Blocked);
        Assert.Empty(saved);
        Assert.Equal(0.5, workspace.Layout.Topology.RectOf(DockZone.Left)!.Value.Width, 4);

        workspace.EndResize(commit: true);
        Assert.Equal(0.4, workspace.Layout.Topology.RectOf(DockZone.Left)!.Value.Width, 4);
        Assert.Single(saved);
    }

    [Fact]
    public void Attached_ends_follow_and_t_junction_zones_on_both_sides_stay_legal()
    {
        // Vertical 3 at 0.75 hangs from the top edge onto the horizontal 1; moving 1 moves its end.
        var t = DockTopology.Default.Draw(0.75, 0.0, 0.75, 0.7, Tol, Tol)!.Result!;
        var limits = new ZoneLimits(new Dictionary<DockZone, (double Width, double Height)> { [DockZone.Bottom] = (0.1, 0.25) }, 0.02, 0.02);

        var range = t.LegalRange(1, limits)!.Value;
        var moved = t.Move(1, 0.95, limits);

        Assert.Equal(0.75, range.Max, 3); // bottom keeps 25 %
        Assert.Equal(0.75, moved.Segments().Single(s => s.Separator.Id == 3).End, 3);
        Assert.Equal(t.Zones.Select(z => z.Zone), moved.Zones.Select(z => z.Zone));
    }

    // ----- Content-aware limits -------------------------------------------------------------------------------------

    [Fact]
    public void Zone_minimums_come_from_the_widgets_largest_width_and_tallest_useful_height()
    {
        var (workspace, module, _) = Create(WorkspaceLayout.Default with { AccessPointZone = DockZone.Right });
        var world = new IpWorld();
        var ip = world.Create(Adapters.EthernetId);
        workspace.AddIp(ip, new IpInstanceLayout(ip.InstanceId, Adapters.EthernetId, DockZone.Right, false, null, false, IpInstanceViewModel.DefaultPingTarget), save: false);

        var right = workspace.ZoneMinimumDips(DockZone.Right);
        var empty = workspace.ZoneMinimumDips(DockZone.Bottom);

        var ap = module.Metrics;
        var ipm = ip.Metrics;
        Assert.Equal(Math.Max(ap.MinWidth, ipm.MinWidth) + WorkspaceViewModel.ZoneChromeWidth, right.Width);
        // r5.1 (authorized policy change, Bridge #issuecomment-7514987514): the hard minimum is the tallest widget's useful
        // height; the stacked sum is what the zone would like (local adaptation), never a hard minimum.
        Assert.Equal(Math.Max(ap.MinHeight, ipm.MinHeight) + WorkspaceViewModel.StackSpacing + WorkspaceViewModel.ZoneChromeHeight, right.Height);
        Assert.Equal(ap.MinHeight + ipm.MinHeight + (2 * WorkspaceViewModel.StackSpacing) + WorkspaceViewModel.ZoneChromeHeight, workspace.ZoneWantedHeightDips(DockZone.Right));
        Assert.Equal((WorkspaceViewModel.EmptyZoneDips, WorkspaceViewModel.EmptyZoneDips), empty);
    }

    [Fact]
    public void Measured_heights_update_the_minimum_without_moving_anything()
    {
        var (workspace, module, saved) = Create();
        var before = workspace.ZoneMinimumDips(DockZone.Left).Height;
        var declared = module.Metrics.MinHeight;
        var changes = 0;
        module.MetricsChanged += (_, _) => changes++;

        module.ReportMeasuredHeights(400, 420);
        module.ReportMeasuredHeights(399.6, 419.7); // rounds to the same DIPs: ignored

        Assert.Equal(1, changes);
        Assert.Equal(before + (400 - declared), workspace.ZoneMinimumDips(DockZone.Left).Height);
        Assert.Equal(420, module.Metrics.PreferredHeight);
        Assert.Empty(saved);
    }

    [Fact]
    public void Separators_stop_before_a_widget_gets_smaller_than_its_minimum()
    {
        var (workspace, module, _) = Create();
        workspace.SetAreaSize(1000, 600);

        Drag(workspace, 2, 0.0);

        var expected = (module.Metrics.MinWidth + WorkspaceViewModel.ZoneChromeWidth) / 1000;
        Assert.Equal(expected, workspace.Layout.Topology.RectOf(DockZone.Left)!.Value.Width, 3);
    }

    [Fact]
    public void A_layout_already_tighter_than_its_content_stays_legal_and_can_only_be_relieved()
    {
        var (workspace, _, _) = Create();
        workspace.SetAreaSize(300, 300); // the AP needs more than half of 300 DIPs

        var range = workspace.Layout.Topology.LegalRange(2, workspace.Limits(workspace.Layout.Topology))!.Value;

        Assert.Equal(0.5, range.Min, 3);  // cannot shrink further
        Assert.True(range.Max > 0.5);     // can grow
    }

    [Fact]
    public void Empty_zones_keep_a_small_structural_minimum()
    {
        var (workspace, _, _) = Create(WorkspaceLayout.Default with { AccessPointVisible = false });
        workspace.SetAreaSize(1000, 1000);

        Drag(workspace, 2, 1.0);

        Assert.Equal(1 - (WorkspaceViewModel.EmptyZoneDips / 1000), workspace.Layout.Topology.RectOf(DockZone.Left)!.Value.Width, 3);
    }

    [Fact]
    public void Required_area_and_overflow_follow_the_content()
    {
        var (workspace, module, _) = Create();
        workspace.SetAreaSize(400, 300);

        var (width, _) = workspace.RequiredAreaSize;

        Assert.Equal((module.Metrics.MinWidth + WorkspaceViewModel.ZoneChromeWidth) / 0.5, width, 1);
        Assert.True(workspace.IsOverflowing);
        workspace.SetAreaSize(2000, 2000);
        Assert.False(workspace.IsOverflowing);
    }

    // ----- Auto Fit --------------------------------------------------------------------------------------------------

    [Fact]
    public void Auto_fit_snaps_to_the_preferred_edge_of_the_only_occupied_side()
    {
        var (workspace, module, saved) = Create();
        workspace.SetAreaSize(1000, 600);

        Assert.True(workspace.AutoFitSeparator(2));

        var expected = (module.Metrics.PreferredWidth + WorkspaceViewModel.ZoneChromeWidth) / 1000;
        Assert.Equal(expected, workspace.Layout.Topology.RectOf(DockZone.Left)!.Value.Width, 3);
        Assert.Single(saved);
        Assert.Same(module, Assert.Single(workspace.LeftModules));
    }

    [Fact]
    public void Auto_fit_with_both_sides_occupied_takes_the_nearest_candidate()
    {
        var (workspace, module, _) = Create();
        var world = new IpWorld();
        var ip = world.Create(Adapters.EthernetId);
        workspace.AddIp(ip, new IpInstanceLayout(ip.InstanceId, Adapters.EthernetId, DockZone.Right, false, null, false, IpInstanceViewModel.DefaultPingTarget), save: false);
        workspace.SetAreaSize(1000, 600);

        Assert.True(workspace.AutoFitSeparator(2));

        var leftCandidate = (module.Metrics.PreferredWidth + WorkspaceViewModel.ZoneChromeWidth) / 1000;
        var rightCandidate = 1 - ((ip.Metrics.PreferredWidth + WorkspaceViewModel.ZoneChromeWidth) / 1000);
        var nearest = Math.Abs(leftCandidate - 0.5) <= Math.Abs(rightCandidate - 0.5) ? leftCandidate : rightCandidate;
        Assert.Equal(nearest, workspace.Layout.Topology.RectOf(DockZone.Left)!.Value.Width, 3);
    }

    [Fact]
    public void Auto_fit_does_nothing_without_content_or_without_a_legal_improvement()
    {
        var (empty, _, saved) = Create(WorkspaceLayout.Default with { AccessPointVisible = false });
        empty.SetAreaSize(1000, 600);
        Assert.False(empty.AutoFitSeparator(2));

        var (tight, _, tightSaved) = Create();
        tight.SetAreaSize(300, 300); // preferred width does not fit: no legal improvement
        Assert.False(tight.AutoFitSeparator(2));

        Assert.Empty(saved);
        Assert.Empty(tightSaved);
    }

    // ----- Magnetic merge ------------------------------------------------------------------------------------------

    private static WorkspaceViewModel ThreeColumnsTop(WorkspaceViewModel workspace)
    {
        workspace.IsEditingLayout = true;
        workspace.Tool = LayoutTool.Draw;
        Assert.True(workspace.CommitDraw(0.75, 0.0, 0.75, 0.7, Tol, Tol)); // separator 3 at 0.75 in the top row
        workspace.Tool = LayoutTool.Resize;
        return workspace;
    }

    [Fact]
    public void Merge_is_previewed_without_changes_then_committed_on_release()
    {
        var (workspace, module, _) = Create(WorkspaceLayout.Default with { AccessPointZone = DockZone.Right });
        ThreeColumnsTop(workspace);
        var zones = workspace.Layout.Topology;

        workspace.BeginResize(2);
        workspace.PreviewResize(0.745); // pointer within the snap distance of separator 3

        var preview = workspace.MergePreview;
        Assert.NotNull(preview);
        Assert.True(preview.IsValid);
        Assert.Equal(new[] { DockZone.Right }, preview.Eliminated);
        Assert.True(workspace.Ghost!.Merge);
        Assert.Equal(zones, workspace.Layout.Topology); // nothing changed yet
        Assert.Same(module, Assert.Single(workspace.RightModules));

        workspace.EndResize(commit: true);

        Assert.Equal(3, workspace.Zones.Count);
        Assert.DoesNotContain(workspace.Layout.Topology.Separators, s => s.Id == 2);
        Assert.Same(module, Assert.Single(workspace.LeftModules)); // relocated to the merged zone, still open and docked
        Assert.False(module.IsFloating);

        workspace.UndoLayout();
        Assert.Equal(zones.Separators, workspace.Layout.Topology.Separators);
        Assert.True(workspace.Layout.AccessPointVisible);
    }

    [Fact]
    public void Moving_away_cancels_the_merge_offer_and_a_resize_at_the_minimum_never_merges()
    {
        var (workspace, _, _) = Create();
        ThreeColumnsTop(workspace);

        workspace.BeginResize(2);
        workspace.PreviewResize(0.745);
        Assert.NotNull(workspace.MergePreview);
        workspace.PreviewResize(0.6);
        Assert.Null(workspace.MergePreview);
        workspace.EndResize(commit: true);

        Assert.Equal(3, workspace.Layout.Topology.Separators.Count);
        Assert.Equal(0.6, workspace.Layout.Topology.RectOf(DockZone.Left)!.Value.Width, 3);
    }

    [Fact]
    public void Merge_keeps_t_junctions_by_reattaching_them_to_the_target()
    {
        var t = DockTopology.Default.Draw(0.75, 0.0, 0.75, 0.7, Tol, Tol)!.Result!;
        t = t.Draw(0.0, 0.35, 0.5, 0.35, Tol, Tol)!.Result!; // 4: from the left edge to separator 2

        var merge = t.Merge(2, 3);

        Assert.True(merge.IsValid, merge.Reason);
        Assert.Equal(3, merge.Result!.Separators.Single(s => s.Id == 4).End);
        Assert.Equal(4, merge.Result.Zones.Count);
    }

    [Fact]
    public void Incompatible_merges_are_refused_and_change_nothing()
    {
        var t = DockTopology.Default.Draw(0.75, 0.0, 0.75, 0.7, Tol, Tol)!.Result!;
        var withGapSeparator = t.Draw(0.5, 0.35, 0.75, 0.35, Tol, Tol)!.Result!; // between 2 and 3

        Assert.False(withGapSeparator.Merge(2, 3).IsValid);       // it would vanish silently
        Assert.False(t.Merge(1, 2).IsValid);                      // not parallel
        Assert.Contains("parallel", t.Merge(1, 2).Reason, StringComparison.Ordinal);

        var (workspace, _, saved) = Create();
        ThreeColumnsTop(workspace);
        workspace.Tool = LayoutTool.Draw;
        Assert.True(workspace.CommitDraw(0.5, 0.35, 0.75, 0.35, Tol, Tol));
        workspace.Tool = LayoutTool.Resize;
        var before = workspace.Layout.Topology;
        var saves = saved.Count;

        workspace.BeginResize(2);
        workspace.PreviewResize(0.748);
        Assert.False(workspace.MergePreview!.IsValid);
        workspace.EndResize(commit: true);

        Assert.Equal(before, workspace.Layout.Topology);
        Assert.Equal(saves, saved.Count);
    }

    [Fact]
    public void Expanded_capacity_round_trips_through_json()
    {
        var grid = DockTopologyTests.Grid([0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8], [0.25, 0.5]);

        var restored = DockTopology.FromJson(JsonNode.Parse(grid.ToJson().ToJsonString()));

        Assert.Equal(grid, restored);
    }
}
