using System.Text.Json.Nodes;
using EvaPulse.Core.AccessPoints;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// Phase 6.3.2-a1 — separator alignment, welding and splitting (<see cref="DockTopology.Junctions"/>,
/// <see cref="DockTopology.Reorient"/>, <see cref="DockTopology.SplitAt"/>) and their editing gestures. Distinct from the
/// 6.3.1 parallel merge (which removes zones): every operation here keeps the four zones, their ids and their widgets.
/// The pointer, Shift and context-menu gestures on real windows are checked on Windows (WINDOWS_VALIDATION.md §28).
/// </summary>
public sealed class SeparatorWeldTests
{
    private const double Tol = 0.02;

    /// <summary>Default (horizontal 1 at 0.7, vertical 2 at 0.5 above it) + a vertical 3 below it at <paramref name="x"/>.</summary>
    private static DockTopology TwoSegments(double x)
    {
        var candidate = DockTopology.Default.Draw(x, 0.7, x, 1.0, Tol, Tol);
        Assert.NotNull(candidate);
        Assert.True(candidate.IsValid, candidate.Reason);
        return candidate.Result!;
    }

    private static IEnumerable<(DockZone Zone, ZoneRect Rect)> Areas(DockTopology t) => t.Zones.Select(z => (z.Zone, z.Rect));

    // ----- Topology --------------------------------------------------------------------------------------------------

    [Fact]
    public void Aligned_segments_across_a_separator_form_a_junction_but_stay_independent()
    {
        var t = TwoSegments(0.5);

        var junction = Assert.Single(t.Junctions());
        Assert.Equal((1, 2, 3), (junction.ThroughId, junction.LowId, junction.HighId));
        Assert.True(junction.IsAligned);
        Assert.Equal(SeparatorAxis.Vertical, junction.SegmentAxis);
        Assert.Equal((0.5, 0.7), (junction.X, junction.Y));

        var moved = t.Move(2, 0.4); // equal coordinates never weld by themselves
        Assert.Equal(0.4, moved.Separators.Single(s => s.Id == 2).Position);
        Assert.Equal(0.5, moved.Separators.Single(s => s.Id == 3).Position);
    }

    [Fact]
    public void Weld_makes_the_segments_one_separator_splits_the_other_and_keeps_every_zone_and_id()
    {
        var t = TwoSegments(0.5);
        var junction = Assert.Single(t.Junctions());

        var welded = t.Reorient(junction, out var reason);

        Assert.NotNull(welded);
        Assert.Null(reason);
        Assert.Equal(Areas(t), Areas(welded)); // same rectangles, same ids, same order
        Assert.Equal(t.Separators.Count, welded.Separators.Count); // capacity unchanged
        var vertical = welded.Separators.Single(s => s.Id == 2);
        Assert.Equal((SeparatorAxis.Vertical, (int?)null, (int?)null), (vertical.Axis, vertical.Start, vertical.End)); // continuous
        var left = welded.Separators.Single(s => s.Id == 1);
        var right = welded.Separators.Single(s => s.Axis == SeparatorAxis.Horizontal && s.Id != 1);
        Assert.Equal(((int?)null, (int?)2), (left.Start, left.End));
        Assert.Equal(((int?)2, (int?)null), (right.Start, right.End));

        // Moving the welded separator now moves both former segments together.
        var moved = welded.Move(2, 0.4);
        Assert.All(moved.Zones.Where(z => z.Rect.X < 0.01), z => Assert.Equal(0.4, z.Rect.Width, 4));
    }

    [Fact]
    public void Reorienting_the_new_junction_is_the_inverse_split()
    {
        var t = TwoSegments(0.5);
        var welded = t.Reorient(Assert.Single(t.Junctions()), out _)!;

        var inverse = Assert.Single(welded.Junctions());
        Assert.Equal(SeparatorAxis.Horizontal, inverse.SegmentAxis); // seen from the welded line: split it, weld the horizontal
        var back = welded.Reorient(inverse, out var reason);

        Assert.NotNull(back);
        Assert.Null(reason);
        Assert.Equal(Areas(t), Areas(back));
        var horizontal = back.Separators.Single(s => s.Id == 1);
        Assert.Equal(((int?)null, (int?)null), (horizontal.Start, horizontal.End)); // continuous again
        Assert.Equal(2, back.Separators.Count(s => s.Axis == SeparatorAxis.Vertical)); // two independent segments
        var lower = back.Separators.Single(s => s.Axis == SeparatorAxis.Vertical && s.Id != 2);
        Assert.Equal(0.6, back.Move(lower.Id, 0.6).Separators.Single(s => s.Id == lower.Id).Position); // they move on their own
    }

    [Fact]
    public void Separators_ending_on_a_split_piece_follow_the_piece_under_them()
    {
        var t = TwoSegments(0.5);
        t = t.Draw(0.8, 0.7, 0.8, 1.0, Tol, Tol)!.Result!; // a second vertical below, on the right part (id 4)
        var junction = t.Junctions().Single(j => j.HighId == 3);

        var welded = t.Reorient(junction, out var reason);

        Assert.NotNull(welded);
        Assert.Null(reason);
        var rightPiece = welded.Separators.Single(s => s.Axis == SeparatorAxis.Horizontal && s.Start == 2);
        Assert.Equal(rightPiece.Id, welded.Separators.Single(s => s.Id == 4).Start); // re-anchored, no orphaned end
        Assert.Equal(Areas(t), Areas(welded));
    }

    [Fact]
    public void Nearly_aligned_or_vanished_junctions_are_refused_without_change()
    {
        var t = TwoSegments(0.52);
        Assert.Empty(t.Junctions()); // not aligned: nothing to weld
        var near = Assert.Single(t.Junctions(tolerance: 0.05));
        Assert.False(near.IsAligned);

        Assert.Null(t.Reorient(near, out var reason));
        Assert.Contains("not aligned", reason, StringComparison.Ordinal);
        Assert.Null(t.Reorient(near with { ThroughId = 99 }, out reason));
        Assert.Contains("no longer exists", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_plain_crossing_can_be_split_on_either_axis_within_capacity()
    {
        var t = DockTopology.Default.Draw(0.25, 0.0, 0.25, 1.0, Tol, Tol)!.Result!; // edge to edge: crosses horizontal 1 (id 3)
        var crossing = Assert.Single(t.Crossings());
        Assert.Equal((3, 1), (crossing.VerticalId, crossing.HorizontalId));

        var split = t.SplitAt(3, 1, out var reason);

        Assert.NotNull(split);
        Assert.Null(reason);
        Assert.Equal(Areas(t), Areas(split));
        Assert.Equal(t.Separators.Count + 1, split.Separators.Count);
        Assert.Empty(split.Crossings());
        Assert.Single(split.Junctions()); // the two new segments are aligned: weldable again

        // Capacity: at 16 separators a split (one more) is refused with a reason, nothing changed.
        var full = t;
        for (var x = 0.33; full.Separators.Count < DockTopology.MaxSeparators; x += 0.04)
        {
            full = full.Draw(x, 0.0, x, 0.7, 0.001, 0.001)!.Result ?? full;
        }

        var fullCrossing = full.Crossings().First();
        Assert.Null(full.SplitAt(fullCrossing.VerticalId, fullCrossing.HorizontalId, out reason));
        Assert.Contains("At most", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Welded_layouts_round_trip_through_json_unchanged()
    {
        var t = TwoSegments(0.5);
        var welded = t.Reorient(Assert.Single(t.Junctions()), out _)!;

        var restored = DockTopology.FromJson(JsonNode.Parse(welded.ToJson().ToJsonString()));

        Assert.Equal(welded, restored);
    }

    // ----- Editing: snap, Shift + release, menu, undo ----------------------------------------------------------------

    private static (WorkspaceViewModel Workspace, AccessPointModuleViewModel Module) Create(DockTopology topology)
    {
        var layout = WorkspaceLayout.Default with { Topology = topology };
        var module = new AccessPointModuleViewModel(new AccessPointDirectory(Ap.Vendors()), layout, new ManualTime());
        var workspace = new WorkspaceViewModel(layout, module, ipModules: true);
        workspace.SetAreaSize(1000, 800); // snap: 8 DIPs = 0.008 of the width
        return (workspace, module);
    }

    [Fact]
    public void Plain_release_near_a_collinear_segment_only_aligns()
    {
        var (workspace, module) = Create(TwoSegments(0.52));

        workspace.BeginResize(3);
        workspace.PreviewResize(0.505); // within 8 DIPs of the segment above
        Assert.NotNull(workspace.Ghost!.Junction); // alignment cue
        Assert.Equal(0.5, workspace.Ghost.Position);
        workspace.EndResize(commit: true);

        var t = workspace.Layout.Topology;
        Assert.Equal(0.5, t.Separators.Single(s => s.Id == 3).Position);
        Assert.Equal(3, t.Separators.Count); // still two independent segments
        Assert.True(Assert.Single(workspace.Junctions).IsAligned);
        Assert.Same(module, Assert.Single(workspace.LeftModules));
    }

    [Fact]
    public void Shift_release_on_an_alignment_welds_in_one_undoable_step()
    {
        var before = TwoSegments(0.52);
        var (workspace, module) = Create(before);
        workspace.IsEditingLayout = true;

        workspace.BeginResize(3);
        workspace.PreviewResize(0.497);
        workspace.EndResize(commit: true, weld: true);

        var t = workspace.Layout.Topology;
        Assert.Null(t.Separators.Single(s => s.Id == 2).End); // continuous vertical
        Assert.DoesNotContain(t.Separators, s => s.Id == 3);
        Assert.Equal(4, t.Zones.Count);
        Assert.Same(module, Assert.Single(workspace.LeftModules)); // no widget moved
        Assert.Equal(1, workspace.UndoCount);

        workspace.UndoLayout(); // one step back: neither welded nor aligned
        Assert.Equal(before, workspace.Layout.Topology);
    }

    [Fact]
    public void Shift_release_away_from_any_alignment_is_an_ordinary_resize()
    {
        var (workspace, _) = Create(TwoSegments(0.52));

        workspace.BeginResize(3);
        workspace.PreviewResize(0.7);
        Assert.Null(workspace.Ghost!.Junction);
        workspace.EndResize(commit: true, weld: true);

        Assert.Equal(0.7, workspace.Layout.Topology.Separators.Single(s => s.Id == 3).Position);
        Assert.Equal(3, workspace.Layout.Topology.Separators.Count);
    }

    [Fact]
    public void Junction_menu_welds_and_splits_back_and_parallel_merge_is_unchanged()
    {
        var (workspace, module) = Create(TwoSegments(0.5));
        workspace.IsEditingLayout = true;
        var zones = workspace.Zones.ToList();

        Assert.True(workspace.ReorientJunction(Assert.Single(workspace.Junctions)));
        Assert.Equal(zones, workspace.Zones.ToList()); // same zone objects (no host rebuilt)
        Assert.True(workspace.ReorientJunction(Assert.Single(workspace.Junctions))); // inverse
        Assert.Equal(2, workspace.UndoCount);
        Assert.Same(module, Assert.Single(workspace.LeftModules));

        Assert.False(workspace.ReorientJunction(new DockJunction(1, 2, 99, SeparatorAxis.Vertical, 0.5, 0.7, true)));
        Assert.Contains("no longer exists", workspace.LayoutMessage, StringComparison.Ordinal);
        Assert.Equal(2, workspace.UndoCount); // refused: nothing pushed

        // The existing parallel merge still eliminates a zone (alignment does not interfere with it).
        var lower = workspace.Layout.Topology.Separators.Single(s => s.Axis == SeparatorAxis.Vertical && s.Id != 2);
        var merge = workspace.Layout.Topology.Merge(2, lower.Id);
        Assert.False(merge.IsValid); // collinear segments do not face each other: never a merge
        Assert.Contains("do not face", merge.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Crossing_menu_splits_either_separator_and_undo_restores_it()
    {
        var crossed = DockTopology.Default.Draw(0.25, 0.0, 0.25, 1.0, Tol, Tol)!.Result!;
        var (workspace, _) = Create(crossed);
        workspace.IsEditingLayout = true;
        var crossing = Assert.Single(workspace.Crossings);

        Assert.True(workspace.SplitAtCrossing(crossing, SeparatorAxis.Horizontal));
        Assert.Empty(workspace.Crossings);
        Assert.Equal(crossed.Zones, workspace.Layout.Topology.Zones);

        workspace.UndoLayout();
        Assert.Equal(crossed, workspace.Layout.Topology);
    }
}
