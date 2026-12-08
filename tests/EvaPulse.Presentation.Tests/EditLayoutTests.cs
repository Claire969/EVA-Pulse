using EvaPulse.Core.AccessPoints;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>Phase 6.1 final refinements: Edit layout mode.</summary>
public sealed class EditLayoutTests
{
    private static (WorkspaceViewModel Workspace, List<WorkspaceLayout> Saved) Create(WorkspaceLayout? layout = null)
    {
        layout ??= WorkspaceLayout.Default;
        var module = new AccessPointModuleViewModel(new AccessPointDirectory(Ap.Vendors()), layout, new ManualTime());
        var workspace = new WorkspaceViewModel(layout, module);
        var saved = new List<WorkspaceLayout>();
        workspace.LayoutChanged += (_, l) => saved.Add(l);
        return (workspace, saved);
    }

    // Phase 6.3 (superseded expectations): the fixed layout collapsed empty zones in normal mode. In the Dynamic
    // Workspace the zones are the user's drawing: once something is docked, every zone stays shown (an empty zone is an
    // intentional empty area); with nothing docked the empty hint replaces the zones, as before.

    [Fact]
    public void Normal_mode_shows_every_drawn_zone_once_a_module_is_docked()
    {
        var (workspace, _) = Create();

        Assert.False(workspace.IsEditingLayout);
        Assert.True(workspace.ZonesVisible);
        Assert.Equal(3, workspace.Zones.Count);
        Assert.Single(workspace.LeftModules);
    }

    [Fact]
    public void Edit_mode_keeps_all_zones_visible_with_a_single_module()
    {
        var (workspace, _) = Create();

        workspace.ToggleEditLayoutCommand.Execute(null);

        Assert.True(workspace.IsEditingLayout);
        Assert.True(workspace.ZonesVisible);
        Assert.Single(workspace.LeftModules); // no fake modules are added
        Assert.Empty(workspace.RightModules);
        Assert.Empty(workspace.BottomModules);
    }

    [Fact]
    public void Edit_mode_shows_zones_even_with_no_module_and_hides_the_empty_hint()
    {
        var (workspace, _) = Create(WorkspaceLayout.Default with { AccessPointVisible = false });
        Assert.True(workspace.IsEmpty);
        Assert.False(workspace.ZonesVisible);

        workspace.IsEditingLayout = true;

        Assert.False(workspace.IsEmpty);
        Assert.True(workspace.ZonesVisible);
    }

    [Fact]
    public void Leaving_edit_mode_keeps_the_committed_sizes()
    {
        var (workspace, saved) = Create();
        workspace.IsEditingLayout = true;
        var vertical = workspace.Layout.Topology.Separators.Single(s => s.Axis == SeparatorAxis.Vertical);
        workspace.BeginResize(vertical.Id);
        workspace.PreviewResize(0.3);
        workspace.EndResize(commit: true);

        workspace.IsEditingLayout = false;

        Assert.Equal(0.3, workspace.Layout.Topology.RectOf(DockZone.Left)!.Value.Width, 3);
        Assert.Equal(0.3, saved[^1].Topology.RectOf(DockZone.Left)!.Value.Width, 3);
    }

    [Fact]
    public void Edit_mode_is_not_saved_and_does_not_rewrite_the_layout()
    {
        var (workspace, saved) = Create();

        workspace.IsEditingLayout = true;
        workspace.Tool = LayoutTool.Draw;
        workspace.PreviewDraw(0.25, 0.0, 0.25, 0.5, 0.02, 0.02); // preview only
        workspace.IsEditingLayout = false;

        Assert.Empty(saved);
        Assert.Null(workspace.DrawPreview);
    }

    [Fact]
    public void Drag_drop_palette_and_reset_still_work_in_edit_mode()
    {
        var (workspace, _) = Create();
        workspace.IsEditingLayout = true;

        workspace.Move(WorkspaceLayout.AccessPointModuleId, DockZone.Bottom);
        Assert.Single(workspace.BottomModules);

        workspace.Hide(WorkspaceLayout.AccessPointModuleId);
        Assert.True(workspace.Palette[0].IsAvailable);
        Assert.True(workspace.ZonesVisible);

        workspace.Palette[0].PlaceCommand.Execute(null);
        Assert.Single(workspace.BottomModules);

        workspace.Tool = LayoutTool.Draw;
        Assert.True(workspace.CommitDraw(0.25, 0.0, 0.25, 0.7, 0.02, 0.02));
        workspace.ResetLayoutCommand.Execute(null);
        Assert.Equal(DockTopology.Default, workspace.Layout.Topology);
        Assert.Single(workspace.BottomModules); // Reset keeps the module where it is when that zone still exists
        Assert.True(workspace.IsEditingLayout);
    }
}
