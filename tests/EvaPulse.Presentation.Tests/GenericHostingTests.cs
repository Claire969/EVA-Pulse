using System.Text.Json.Nodes;
using EvaPulse.Core.AccessPoints;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Pulsator;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>A minimal module of a type the shell has no code for (6.5-r3 generic hosting).</summary>
internal sealed class SampleModule(string id = "sample") : HostedModule
{
    private DockZone _zone = DockZone.Right;

    public override string Id { get; } = id;

    public override string TypeId => "sample";

    public override string Title => "Sample";

    public override DockZone Zone
    {
        get => _zone;
        set => _zone = value;
    }
}

/// <summary>
/// 6.5-r3 — generic Dock / Workspace hosting: any module docks, moves, detaches, hides and closes through the common
/// path; its placement follows topology changes and replacements; Pulsator and Probe Launcher dock like the others and
/// are restored where they were, stopped, without sending anything; placements of unknown types survive saves.
/// </summary>
public sealed class GenericHostingTests
{
    private static (WorkspaceViewModel Workspace, List<WorkspaceLayout> Saved) CreateWorkspace(WorkspaceLayout? layout = null)
    {
        layout ??= WorkspaceLayout.Default;
        var ap = new AccessPointModuleViewModel(new AccessPointDirectory(Ap.Vendors()), layout, new ManualTime());
        var workspace = new WorkspaceViewModel(layout, ap, ipModules: true);
        var saved = new List<WorkspaceLayout>();
        workspace.LayoutChanged += (_, l) => saved.Add(l);
        return (workspace, saved);
    }

    private static HostedModuleLayout Docked(string id, DockZone zone) => new("sample", id, zone, true, ModuleWindowState.Docked);

    [Fact]
    public void A_module_of_any_type_docks_moves_detaches_and_hides_through_the_common_path()
    {
        var (workspace, saved) = CreateWorkspace();
        var module = new SampleModule();

        workspace.OpenHosted(module, Docked("sample", DockZone.Bottom), save: true);
        Assert.Contains(module, workspace.ModulesIn(DockZone.Bottom));
        Assert.True(module.IsDockedPresentation);
        Assert.Equal(DockZone.Bottom, module.Zone);
        Assert.Contains(module.ZoneChoices, c => c.IsCurrent && c.Zone == DockZone.Bottom);
        Assert.NotEmpty(saved);

        module.MoveTo(DockZone.Left); // "Move to" menu, drop on a zone
        Assert.Contains(module, workspace.ModulesIn(DockZone.Left));
        Assert.DoesNotContain(module, workspace.ModulesIn(DockZone.Bottom));
        Assert.Equal(DockZone.Left, workspace.Layout.HostedModules.Find("sample")!.Zone);

        module.DetachCommand.Execute(null);
        Assert.True(module.IsWindowed);
        Assert.DoesNotContain(module, workspace.ModulesIn(DockZone.Left));
        Assert.True(workspace.Layout.HostedModules.Find("sample")!.Window.Floating);
        Assert.Equal(DockZone.Left, workspace.Layout.HostedModules.Find("sample")!.Zone); // zone remembered

        module.IsPinned = true;
        Assert.True(workspace.Layout.HostedModules.Find("sample")!.Window.Pinned);

        module.DockCommand.Execute(null);
        Assert.Contains(module, workspace.ModulesIn(DockZone.Left));

        module.Hide(); // open and running, no placeholder
        Assert.DoesNotContain(module, workspace.ModulesIn(DockZone.Left));
        Assert.True(workspace.Layout.HostedModules.Find("sample")!.Window.Hidden);
        module.Show(activate: false);
        Assert.Contains(module, workspace.ModulesIn(DockZone.Left));
    }

    [Fact]
    public void Hosted_modules_count_in_zone_minimums_and_follow_a_layout_reset()
    {
        var (workspace, _) = CreateWorkspace();
        var empty = workspace.ZoneMinimumDips(DockZone.Bottom);
        var module = new SampleModule();
        workspace.OpenHosted(module, Docked("sample", DockZone.Bottom), save: true);

        Assert.True(workspace.ZoneMinimumDips(DockZone.Bottom).Height > empty.Height);

        Assert.True(workspace.ResetLayout());
        var zone = workspace.Layout.HostedModules.Find("sample")!.Zone;
        Assert.True(workspace.Layout.Topology.Contains(zone));
        Assert.Contains(module, workspace.ModulesIn(zone));
    }

    [Fact]
    public void Closing_forgets_or_keeps_the_placement_and_a_duplicate_instance_is_refused()
    {
        var (workspace, _) = CreateWorkspace();
        var kept = new SampleModule("sample");
        var forgotten = new SampleModule("sample:two");
        workspace.OpenHosted(kept, Docked("sample", DockZone.Right), save: true);
        workspace.OpenHosted(forgotten, Docked("sample:two", DockZone.Right), save: true);

        Assert.Throws<InvalidOperationException>(() => workspace.OpenHosted(new SampleModule("sample"), Docked("sample", DockZone.Left), save: true));
        Assert.Throws<ArgumentException>(() => workspace.OpenHosted(new SampleModule("other"), Docked("sample", DockZone.Left), save: true));

        workspace.CloseHosted("sample", forget: false);
        workspace.CloseHosted("sample:two", forget: true);

        Assert.Empty(workspace.HostedModules);
        Assert.Empty(workspace.ModulesIn(DockZone.Right));
        var entry = Assert.Single(workspace.Layout.HostedModules);
        Assert.Equal("sample", entry.InstanceId);
        Assert.False(entry.Open);
        kept.IsPinned = true; // a closed module no longer writes its placement
        Assert.False(workspace.Layout.HostedModules[0].Window.Pinned);
    }

    [Fact]
    public void A_replacement_never_drops_an_open_hosted_module()
    {
        var (workspace, _) = CreateWorkspace();
        var module = new SampleModule();
        workspace.OpenHosted(module, Docked("sample", DockZone.Bottom), save: true);

        workspace.ReplaceLayout(WorkspaceLayout.Default); // configuration restore without it
        Assert.True(workspace.Layout.HostedModules.Find("sample")!.Open);
        Assert.Contains(module, workspace.ModulesIn(DockZone.Bottom));

        workspace.ReplaceLayout(workspace.Layout.WithoutSession()); // reset: closed in the file, still open here
        Assert.True(workspace.Layout.HostedModules.Find("sample")!.Open);
        Assert.Contains(module, workspace.ModulesIn(DockZone.Bottom));
    }

    [Fact]
    public async Task A_pulsator_docks_and_is_restored_docked_stopped_and_silent()
    {
        string file;
        Guid id;
        await using (var first = new Harness())
        {
            var vm = first.ViewModel;
            vm.IsWorkspaceVisible = true;
            var pulsator = vm.AddPulsator(null);
            id = pulsator.InstanceId;
            Assert.True(pulsator.IsWindowed); // a new Pulsator still opens in its window
            pulsator.MoveTo(DockZone.Bottom);
            Assert.True(pulsator.IsDockedPresentation);
            Assert.Contains(pulsator, vm.Workspace.ModulesIn(DockZone.Bottom));
            Assert.Contains(pulsator, vm.OpenModules);
            file = first.Files.Files[Harness.SettingsPath];
        }

        await using var second = new Harness(file);
        var restored = Assert.Single(second.ViewModel.Pulsators);
        Assert.Equal(id, restored.InstanceId);
        Assert.True(restored.IsDockedPresentation);
        Assert.Contains(restored, second.ViewModel.Workspace.ModulesIn(DockZone.Bottom));
        Assert.Equal(PulsatorRunState.Stopped, restored.RunState);
        var snapshot = second.ViewModel.Pulse.GetSnapshot(); // restoring subscribes and sends nothing for it
        Assert.DoesNotContain(snapshot.Streams.SelectMany(st => st.Consumers), c => c.ConsumerId.StartsWith("pulsator", StringComparison.Ordinal));

        restored.CloseCommand.Execute(null); // stopped: closes without asking
        Assert.Null(second.ViewModel.Workspace.HostedPlacement(restored.Id)); // a closed Pulsator is forgotten
        Assert.DoesNotContain(restored, second.ViewModel.Workspace.ModulesIn(DockZone.Bottom));
    }

    [Fact]
    public async Task A_6_5_r2_pulsator_without_workspace_placement_keeps_its_window_state()
    {
        string file;
        await using (var first = new Harness())
        {
            var pulsator = first.ViewModel.AddPulsator(null);
            pulsator.Bounds = new WindowBounds(100, 60, 420, 360);
            pulsator.IsPinned = true;
            file = first.Files.Files[Harness.SettingsPath];
        }

        // An r2 file: the Pulsator's window state is only in its own section.
        var root = JsonNode.Parse(file)!.AsObject();
        var modules = root[EvaPulse.Presentation.MainViewModel.WorkspaceSection]!["modules"]!.AsArray();
        foreach (var entry in modules.OfType<JsonObject>().Where(m => (string?)m["id"] == "pulsator").ToList())
        {
            modules.Remove(entry);
        }

        await using var second = new Harness(root.ToJsonString());
        var restored = Assert.Single(second.ViewModel.Pulsators);
        Assert.True(restored.IsWindowed);
        Assert.True(restored.IsPinned);
        Assert.Equal(new WindowBounds(100, 60, 420, 360), restored.Bounds);
        Assert.NotNull(second.ViewModel.Workspace.HostedPlacement(restored.Id)); // migrated into the common form
    }

    [Fact]
    public async Task The_probe_launcher_docks_keeps_its_zone_and_is_closed_at_launch()
    {
        string file;
        await using (var first = new Harness())
        {
            var vm = first.ViewModel;
            vm.IsWorkspaceVisible = true;
            vm.ToggleProbeLauncherCommand.Execute(null);
            vm.ProbeLauncher.MoveTo(DockZone.Left);
            Assert.Contains(vm.ProbeLauncher, vm.Workspace.ModulesIn(DockZone.Left));
            file = first.Files.Files[Harness.SettingsPath];
        }

        await using var second = new Harness(file);
        var vm2 = second.ViewModel;
        vm2.IsWorkspaceVisible = true;
        Assert.False(vm2.IsProbeLauncherOpen);
        Assert.DoesNotContain(vm2.ProbeLauncher, vm2.Workspace.ModulesIn(DockZone.Left));
        Assert.False(vm2.Workspace.HostedPlacement(vm2.ProbeLauncher.Id)!.Open);

        vm2.ToggleProbeLauncherCommand.Execute(null); // explicit opening: back in its zone
        Assert.True(vm2.ProbeLauncher.IsDockedPresentation);
        Assert.Contains(vm2.ProbeLauncher, vm2.Workspace.ModulesIn(DockZone.Left));

        vm2.IsWorkspaceVisible = false; // collapsed shell: an explicit show recalls it as a window, zone kept
        vm2.ProbeLauncher.Hide();
        vm2.ToggleProbeLauncherCommand.Execute(null);
        Assert.True(vm2.ProbeLauncher.IsRecalled);
        Assert.Equal(DockZone.Left, vm2.Workspace.HostedPlacement(vm2.ProbeLauncher.Id)!.Zone);
    }

    [Fact]
    public async Task Placements_of_unknown_module_types_survive_every_save()
    {
        string file;
        await using (var first = new Harness())
        {
            first.ViewModel.AddPulsator(null);
            file = first.Files.Files[Harness.SettingsPath];
        }

        var root = JsonNode.Parse(file)!.AsObject();
        root[EvaPulse.Presentation.MainViewModel.WorkspaceSection]!["modules"]!.AsArray().Add(JsonNode.Parse("""
            { "id": "spectrum", "instance": "spectrum", "zone": "bottom", "open": true, "floating": false, "channels": [ 1, 6, 11 ] }
            """));

        await using var second = new Harness(root.ToJsonString());
        Assert.DoesNotContain(second.ViewModel.OpenModules, m => m.TypeId == "spectrum"); // never hosted
        second.ViewModel.Workspace.ResetLayout(); // rewrites the workspace section
        second.ViewModel.Pulsators[0].IsPinned = true;

        var saved = second.Files.Files[Harness.SettingsPath];
        Assert.Contains("\"channels\":[1,6,11]", saved.Replace(" ", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal).Replace("\r", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("\"spectrum\"", saved, StringComparison.Ordinal);
    }
}
