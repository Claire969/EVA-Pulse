using System.Text.Json.Nodes;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// Phase 6.2.2-a4 — one Pulse shell, two modes (compact Pulse Dock / expanded Pulse Workspace): mode state, tray recall,
/// persistence and migration, and what mode changes must never do. Window geometry, maximize within the work area,
/// DPI and monitors are checked on Windows (WINDOWS_VALIDATION.md §22).
/// </summary>
public sealed class PulseShellTests
{
    [Fact]
    public async Task Expanding_shows_the_shell_and_hiding_it_comes_back_compact()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var vm = h.ViewModel;
        Assert.True(vm.IsLauncherVisible);
        Assert.False(vm.IsWorkspaceVisible); // fresh start: compact

        vm.IsLauncherVisible = false;
        vm.ShowPulseWorkspace();
        Assert.True(vm.IsLauncherVisible); // expanded implies the shell is shown (one window)
        Assert.True(vm.IsWorkspaceVisible);

        vm.IsLauncherVisible = false; // X / Alt+F4: hide the shell
        Assert.False(vm.IsWorkspaceVisible);

        vm.ShowPulseDock();
        Assert.True(vm.IsLauncherVisible);
        Assert.False(vm.IsWorkspaceVisible);
    }

    [Fact]
    public async Task Tray_recall_brings_a_hidden_shell_back_compact_and_keeps_a_visible_one_in_its_mode()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var vm = h.ViewModel;

        vm.ShowPulseWorkspace();
        vm.RecallShellFromTray();
        Assert.True(vm.IsWorkspaceVisible); // visible expanded shell: stays expanded (the view only brings it forward)

        vm.IsLauncherVisible = false;
        vm.RecallShellFromTray();
        Assert.True(vm.IsLauncherVisible);
        Assert.False(vm.IsWorkspaceVisible); // hidden shell: compact Pulse Dock
        Assert.Equal(TrayTarget.Launcher, vm.TrayRoute());
    }

    [Fact]
    public async Task Collapsing_closes_nothing_and_keeps_drafts_pins_and_placements()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var vm = h.ViewModel;
        var docked = h.OpenWorkspaceWithFirstInstance(); // expanded, AP + IP docked
        var floating = vm.AddIpInstance(Adapters.EthernetId, null)!;
        floating.DetachCommand.Execute(null);
        floating.PinCommand.Execute(null);
        docked.AddressText = "10.0.0.20";
        var before = vm.OpenModules.Count;

        vm.Launcher.ToggleWorkspaceCommand.Execute(null); // Workspace tile: collapse

        Assert.False(vm.IsWorkspaceVisible);
        Assert.Equal(before, vm.OpenModules.Count);
        Assert.Contains(docked, vm.Workspace.RightModules); // still docked: hidden with the work area, not detached
        Assert.False(docked.IsFloating);
        Assert.Equal("10.0.0.20", docked.AddressText);
        Assert.True(floating.IsFloating);
        Assert.True(floating.IsPinned);
        Assert.False(vm.IsRunning); // mode changes start nothing
    }

    [Fact]
    public async Task Only_explicit_docking_expands_the_shell_and_compact_selection_never_does()
    {
        // Phase 6.3.2 (supersedes the a4 "showing a docked module from the Dock expands the shell" expectation);
        // Phase 6.3.2-a1: the compact window is the instance's one window, recalled for its Workspace-assigned widget.
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var vm = h.ViewModel;
        var ip = vm.AddIpInstance(Adapters.WifiId, null)!; // compact: shown as a recalled window
        Assert.True(ip.IsWindowed);
        Assert.True(ip.IsRecalled);
        Assert.False(ip.IsDetached); // Workspace-assigned: never forced to "detached"
        Assert.False(vm.IsWorkspaceVisible);

        ip.DockCommand.Execute(null); // explicit docking
        Assert.True(vm.IsWorkspaceVisible);
        Assert.False(ip.IsWindowed);

        vm.ShowPulseDock();
        vm.Launcher.Find(ip.Id)!.ActivateCommand.Execute(null); // docked module chosen in the Dock: recalled, no expansion
        Assert.False(vm.IsWorkspaceVisible);
        Assert.True(ip.IsWindowed);
        Assert.True(ip.IsRecalled);
        Assert.False(ip.IsDetached); // never detached implicitly
    }

    [Fact]
    public async Task Expanded_placement_is_saved_and_old_desktop_sections_default_to_maximized()
    {
        string saved;
        await using (var h = new Harness())
        {
            h.ViewModel.SaveExpandedWindow(new WindowBounds(-1800, 40, 1200, 800), maximized: false);
            h.ViewModel.SaveLauncherWindow(new WindowBounds(200, 10, 420, 120));
            saved = h.Files.Files[Harness.SettingsPath];
        }

        await using var again = new Harness(saved);
        Assert.Equal(new WindowBounds(-1800, 40, 1200, 800), again.ViewModel.Desktop.ExpandedBounds); // negative coordinates kept
        Assert.False(again.ViewModel.Desktop.ExpandedMaximized);
        Assert.Equal(200, again.ViewModel.Desktop.LauncherBounds!.Left);

        var warnings = new List<string>();
        var old = DesktopLayout.FromJson(JsonNode.Parse("""{ "launcherVisible": true, "workspaceVisible": true }"""), warnings);
        Assert.True(old.ExpandedMaximized);
        Assert.Null(old.ExpandedBounds);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task Workspace_at_start_shows_the_shell_even_if_the_dock_was_hidden()
    {
        await using var h = new Harness(
            """{ "schemaVersion": 1, "desktop": { "version": 1, "launcherVisible": false, "workspaceVisible": false, "startWithWorkspace": true } }""",
            adapters: [Adapters.Wifi]);

        Assert.True(h.ViewModel.IsWorkspaceVisible);
        Assert.True(h.ViewModel.IsLauncherVisible); // one shell: expanded implies shown
        Assert.Empty(h.ViewModel.IpInstances);      // still no instrument created by the start-up
    }
}
