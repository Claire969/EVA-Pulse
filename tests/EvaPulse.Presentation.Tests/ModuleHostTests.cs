using System.Text.Json.Nodes;
using EvaPulse.Core.AccessPoints;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// Phase 6.2.2 — common module host, Launcher, Workspace vs desktop-only use, tray routing. These tests cover the
/// lifecycle, routing and persistence in the view models; real windows, foreground and DPI are checked manually
/// (WINDOWS_VALIDATION.md §18).
/// </summary>
public sealed class ModuleHostTests
{
    private static (WorkspaceViewModel Workspace, AccessPointModuleViewModel Module, List<WorkspaceLayout> Saved) CreateWorkspace(WorkspaceLayout? layout = null)
    {
        layout ??= WorkspaceLayout.Default;
        var module = new AccessPointModuleViewModel(new AccessPointDirectory(Ap.Vendors()), layout, new ManualTime());
        var workspace = new WorkspaceViewModel(layout, module, ipModules: true);
        var saved = new List<WorkspaceLayout>();
        workspace.LayoutChanged += (_, l) => saved.Add(l);
        return (workspace, module, saved);
    }

    // ----- Common header commands ------------------------------------------------------------------------------

    [Fact]
    public void Header_commands_follow_the_placement()
    {
        var (_, module, _) = CreateWorkspace();

        Assert.Equal(ModulePlacement.Docked, module.Placement);
        Assert.True(module.SettingsCommand.CanExecute(null));
        Assert.True(module.DetachCommand.CanExecute(null));
        Assert.False(module.DockCommand.CanExecute(null));
        Assert.False(module.MinimizeCommand.CanExecute(null)); // floating-only: the dashboard is never minimised for it
        Assert.False(module.PinCommand.CanExecute(null));
        Assert.Contains("detached windows only", module.MinimizeToolTip, StringComparison.Ordinal);

        module.ToggleDockCommand.Execute(null);
        Assert.Equal(ModulePlacement.Visible, module.Placement);
        Assert.True(module.MinimizeCommand.CanExecute(null));
        Assert.True(module.PinCommand.CanExecute(null));

        module.MinimizeCommand.Execute(null);
        Assert.Equal(ModulePlacement.Minimized, module.Placement);
        Assert.False(module.MinimizeCommand.CanExecute(null));
    }

    [Fact]
    public void Settings_opens_the_module_own_settings_only()
    {
        var (_, module, _) = CreateWorkspace();
        var asked = 0;
        module.SettingsRequested += (_, _) => asked++;

        module.SettingsCommand.Execute(null);

        Assert.Equal(1, asked);
    }

    [Fact]
    public void Pin_survives_minimize_restore_and_dock_detach_and_is_never_forced()
    {
        var (workspace, module, _) = CreateWorkspace();
        var activations = 0;
        module.WindowActivationRequested += (_, _) => activations++;

        module.DetachCommand.Execute(null);
        module.PinCommand.Execute(null);
        module.MinimizeCommand.Execute(null);
        module.Restore();
        Assert.True(module.IsPinned);
        Assert.False(module.IsMinimized);

        module.DockCommand.Execute(null);
        module.DetachCommand.Execute(null);
        Assert.True(module.IsPinned);
        Assert.True(workspace.Layout.AccessPointPinned);
        Assert.Equal(3, activations); // Detach, Restore, Detach — never Pin or Minimize
    }

    [Fact]
    public void Docking_a_module_minimized_elsewhere_clears_minimized_and_asks_for_the_workspace()
    {
        var world = new IpWorld();
        var vm = world.Create(Adapters.EthernetId);
        var docked = 0;
        vm.DockRequested += (_, _) => docked++;

        vm.DetachCommand.Execute(null);
        vm.MinimizeCommand.Execute(null);
        vm.ToggleDockCommand.Execute(null);

        Assert.False(vm.IsFloating);
        Assert.False(vm.IsMinimized);
        Assert.Equal(1, docked);
        vm.IsMinimized = true; // ignored while docked
        Assert.False(vm.IsMinimized);
    }

    // ----- Access Point on the common host -----------------------------------------------------------------------

    [Fact]
    public void Access_point_detaches_docks_closes_and_reopens_with_its_placement()
    {
        var (workspace, module, saved) = CreateWorkspace();

        module.DetachCommand.Execute(null);
        Assert.DoesNotContain(module, workspace.LeftModules);
        Assert.True(saved[^1].AccessPointFloating);
        Assert.True(workspace.IsAccessPointOpen);

        module.CloseCommand.Execute(null); // same as its former ✕
        Assert.False(workspace.IsAccessPointOpen);
        Assert.True(workspace.Layout.AccessPointFloating); // remembered for the next explicit opening
        Assert.True(workspace.Palette[0].IsAvailable);

        workspace.OpenAccessPoint(floating: workspace.Layout.AccessPointFloating);
        Assert.True(workspace.IsAccessPointOpen);
        Assert.True(module.IsFloating);

        module.DockCommand.Execute(null);
        Assert.Same(module, Assert.Single(workspace.LeftModules));
        Assert.False(workspace.Layout.AccessPointFloating);
    }

    [Fact]
    public void Access_point_window_state_round_trips_and_old_files_stay_docked()
    {
        var layout = WorkspaceLayout.Default with
        {
            AccessPointFloating = true,
            AccessPointPinned = true,
            AccessPointBounds = new WindowBounds(100.5, 80, 340, 260),
        };
        var warnings = new List<string>();

        Assert.Equal(layout, WorkspaceLayout.FromJson(JsonNode.Parse(layout.ToJson().ToJsonString()), warnings));
        Assert.Empty(warnings);

        var old = WorkspaceLayout.FromJson(JsonNode.Parse("""{ "modules": [ { "id": "accessPoint", "zone": "right", "style": "gauge" } ] }"""), warnings);
        Assert.False(old.AccessPointFloating);
        Assert.False(old.AccessPointPinned);
        Assert.Null(old.AccessPointBounds);
        Assert.Empty(old.ClosedIpInstances);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Module_settings_stay_in_their_own_scope()
    {
        var (workspace, module, _) = CreateWorkspace();
        var world = new IpWorld();
        var ip = world.Create(Adapters.EthernetId);
        var entry = new IpInstanceLayout(ip.InstanceId, Adapters.EthernetId, DockZone.Right, false, null, false, "9.9.9.9");
        workspace.AddIp(ip, entry, save: true);

        module.Style = SignalStyle.Gauge;
        module.RefreshSeconds = 5;
        Assert.Equal("9.9.9.9", Assert.Single(workspace.Layout.IpInstances).PingTarget);

        workspace.UpdateIp(ip.InstanceId, e => e with { PingTarget = "8.8.8.8", Pinned = true });
        Assert.Equal(SignalStyle.Gauge, workspace.Layout.AccessPointStyle);
        Assert.Equal(5, workspace.Layout.AccessPointRefreshSeconds);
        Assert.False(workspace.Layout.AccessPointPinned);
    }

    // ----- IP instances: close safety and remembered placement ----------------------------------------------------

    [Fact]
    public void Closing_an_ip_instance_with_an_edited_draft_asks_and_no_keeps_it()
    {
        var world = new IpWorld();
        var vm = world.Create(Adapters.EthernetId);
        var released = 0;
        vm.HideRequested += (_, _) => released++;
        vm.AddressText = "10.0.0.20";

        world.ConfirmAnswer = false;
        vm.CloseCommand.Execute(null);
        Assert.Equal(0, released);
        Assert.Equal("10.0.0.20", vm.AddressText);
        Assert.Contains("draft", Assert.Single(world.Questions), StringComparison.Ordinal);

        world.ConfirmAnswer = true;
        vm.CloseCommand.Execute(null);
        Assert.Equal(1, released);
        Assert.Empty(world.Writer.Requests); // closing never writes
    }

    [Fact]
    public async Task A_closed_ip_instance_is_remembered_and_reopened_only_explicitly()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var instance = h.OpenWorkspaceWithFirstInstance();
        instance.DetachCommand.Execute(null);
        instance.PinCommand.Execute(null);
        instance.PingTarget = "9.9.9.9";
        var id = instance.InstanceId;

        h.ViewModel.CloseIpInstance(id);
        Assert.Empty(h.ViewModel.IpInstances);
        Assert.Equal(id, Assert.Single(h.ViewModel.Workspace.Layout.ClosedIpInstances).InstanceId);
        Assert.DoesNotContain(h.ViewModel.OpenModules, m => m is IpConfig.IpInstanceViewModel); // nothing reopened by itself

        var reopened = h.ViewModel.AddIpInstance(Adapters.WifiId, null)!;
        Assert.Equal(id, reopened.InstanceId); // same identity
        Assert.True(reopened.IsFloating);
        Assert.True(reopened.IsPinned);
        Assert.Equal("9.9.9.9", reopened.PingTarget);
        Assert.Empty(h.ViewModel.Workspace.Layout.ClosedIpInstances);
        Assert.Single(h.ViewModel.IpInstances); // no duplicate
    }

    [Fact]
    public void Closed_ip_placements_round_trip_separately_from_open_ones()
    {
        var open = new IpInstanceLayout(Guid.NewGuid(), Adapters.WifiId, DockZone.Left, false, null, false, "1.1.1.1");
        var closed = new IpInstanceLayout(Guid.NewGuid(), Adapters.EthernetId, DockZone.Bottom, true, new WindowBounds(10, 20, 330, 400), true, "9.9.9.9");
        var layout = WorkspaceLayout.Default with { IpInstances = new IpInstanceList([open]), ClosedIpInstances = new IpInstanceList([closed]) };
        var warnings = new List<string>();

        var restored = WorkspaceLayout.FromJson(JsonNode.Parse(layout.ToJson().ToJsonString()), warnings);

        Assert.Equal(layout, restored);
        Assert.Equal(open, Assert.Single(restored.IpInstances));
        Assert.Equal(closed, Assert.Single(restored.ClosedIpInstances));
    }

    // ----- Workspace vs desktop-only, Launcher ------------------------------------------------------------------

    [Fact]
    public async Task Hiding_the_workspace_closes_nothing_and_docked_modules_keep_their_place()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var ip = h.OpenWorkspaceWithFirstInstance();
        var before = h.ViewModel.OpenModules.Count;

        h.ViewModel.IsWorkspaceVisible = false;

        Assert.Equal(before, h.ViewModel.OpenModules.Count);
        Assert.Contains(ip, h.ViewModel.Workspace.RightModules); // its zone and order are unchanged
        // Phase 6.3.2-a1: still docked (only its docked presentation is out of sight); supersedes the 6.3.2 "Hidden".
        Assert.Equal("Docked", h.ViewModel.Launcher.Find(ip.Id)!.StateText);
        Assert.Contains("collapsed", h.ViewModel.Launcher.Find(ip.Id)!.ToolTip, StringComparison.Ordinal);
        Assert.Equal(TrayTarget.Launcher, h.ViewModel.TrayRoute());

        ip.Show(); // explicit recall while collapsed: a window, its zone kept
        Assert.True(ip.IsRecalled);
        Assert.Equal(DockZone.Right, ip.Zone);
        ip.DockCommand.Execute(null); // explicit docking from compact mode shows the Workspace again
        Assert.True(h.ViewModel.IsWorkspaceVisible);
        Assert.Contains(ip, h.ViewModel.Workspace.RightModules);
    }

    [Fact]
    public async Task Desktop_state_is_saved_and_never_starts_with_nothing_reachable()
    {
        string saved;
        await using (var h = new Harness())
        {
            Assert.False(h.ViewModel.IsWorkspaceVisible); // fresh start: Pulse Dock only
            Assert.True(h.ViewModel.IsLauncherVisible);
            h.ViewModel.IsLauncherPinned = true;
            h.ViewModel.IsLauncherVisible = false;
            saved = h.Files.Files[Harness.SettingsPath];
        }

        await using var again = new Harness(saved);
        Assert.False(again.ViewModel.IsWorkspaceVisible);
        Assert.True(again.ViewModel.IsLauncherPinned);
        Assert.True(again.ViewModel.IsLauncherVisible); // recovery: nothing but the tray would be shown → Pulse Dock

        var warnings = new List<string>();
        Assert.Equal(DesktopLayout.Default, DesktopLayout.FromJson(null, warnings));
        Assert.False(DesktopLayout.FromJson(JsonNode.Parse("""{ "workspaceVisible": "no" }"""), warnings).WorkspaceVisible);
        Assert.Single(warnings);
    }

    [Fact]
    public async Task Launcher_lists_every_instrument_with_a_text_state_and_stable_identity()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var launcher = h.ViewModel.Launcher;
        var ip = h.OpenWorkspaceWithFirstInstance();
        var apItem = launcher.Find(WorkspaceLayout.AccessPointModuleId)!;
        var ipItem = launcher.Find(ip.Id)!;

        Assert.Equal(2, launcher.Items.Count);
        Assert.Equal("Docked", apItem.StateText);
        Assert.Contains("docked", apItem.ToolTip, StringComparison.Ordinal);

        ip.DetachCommand.Execute(null);
        Assert.Same(ipItem, launcher.Find(ip.Id)); // updated in place
        Assert.Equal("Window", ipItem.StateText);
        ip.MinimizeCommand.Execute(null);
        Assert.Equal("Minimized", ipItem.StateText);
        Assert.Contains("Minimized", ipItem.AutomationName, StringComparison.Ordinal);

        h.ViewModel.AccessPoint.CloseCommand.Execute(null);
        Assert.Equal("Closed", apItem.StateText);
        Assert.Null(apItem.Module);
        Assert.False(apItem.CloseCommand.CanExecute(null));
    }

    [Fact]
    public async Task Launcher_click_opens_or_toggles_one_widget_and_never_closes_it()
    {
        // Phase 6.3.2-a1: a tile / flyout row toggles one widget in both shell modes (supersedes "never toggles off").
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var launcher = h.ViewModel.Launcher;
        var ip = h.OpenWorkspaceWithFirstInstance();
        var ap = h.ViewModel.AccessPoint;
        HostedModule? focused = null;
        h.ViewModel.ModuleFocusRequested += (_, m) => focused = m;
        var activations = 0;
        ip.WindowActivationRequested += (_, _) => activations++;

        // Expanded mode, docked and visible: hidden (still open, zone kept); again: back in its zone, brought into view.
        launcher.Find(ip.Id)!.ActivateCommand.Execute(null);
        Assert.True(ip.IsHidden);
        Assert.DoesNotContain(ip, h.ViewModel.Workspace.RightModules);
        Assert.Contains(ip, h.ViewModel.IpInstances);
        launcher.Find(ip.Id)!.ActivateCommand.Execute(null);
        Assert.False(ip.IsHidden);
        Assert.Contains(ip, h.ViewModel.Workspace.RightModules);
        Assert.Same(ip, focused);

        // Minimised window: restored and brought forward; clicked again while shown: hidden (not closed).
        ip.DetachCommand.Execute(null);
        ip.MinimizeCommand.Execute(null);
        launcher.Find(ip.Id)!.ActivateCommand.Execute(null);
        Assert.False(ip.IsMinimized);
        Assert.True(ip.IsWindowed);
        Assert.Equal(2, activations); // Detach, restore
        launcher.Find(ip.Id)!.ActivateCommand.Execute(null);
        Assert.True(ip.IsHidden);
        Assert.True(ip.IsDetached); // hosting kept: shown again as its window
        Assert.Single(h.ViewModel.IpInstances);

        // Closed, compact mode: opened as a recalled window; its Workspace memory (zone) is kept.
        ap.CloseCommand.Execute(null);
        h.ViewModel.IsWorkspaceVisible = false;
        launcher.Find(ap.Id)!.ActivateCommand.Execute(null);
        Assert.True(h.ViewModel.Workspace.IsAccessPointOpen);
        Assert.True(ap.IsRecalled);
        Assert.True(ap.IsWindowed);
        Assert.Equal(DockZone.Left, ap.Zone);
        Assert.False(h.ViewModel.IsWorkspaceVisible);
    }

    [Fact]
    public async Task Launcher_close_uses_the_module_safeguards_and_add_ip_never_duplicates()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var launcher = h.ViewModel.Launcher;
        var ip = h.OpenWorkspaceWithFirstInstance();
        ip.AddressText = "10.0.0.20";

        h.ConfirmAnswer = false;
        launcher.Find(ip.Id)!.CloseCommand.Execute(null);
        Assert.Single(h.ViewModel.IpInstances); // edited draft kept
        Assert.Single(h.ConfirmMessages);

        launcher.AddIpCommand.Execute(null); // Ethernet is free
        launcher.AddIpCommand.Execute(null); // nothing free: the existing instance is shown instead
        Assert.Equal(2, h.ViewModel.IpInstances.Count);
        Assert.Equal(2, h.ViewModel.IpInstances.Select(i => i.AdapterId).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task Detach_minimize_restore_and_dock_keep_one_instance_and_its_draft()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var ip = h.OpenWorkspaceWithFirstInstance();
        ip.AddressText = "10.0.0.20";

        ip.DetachCommand.Execute(null);
        ip.MinimizeCommand.Execute(null);
        ip.Restore();
        ip.DockCommand.Execute(null);

        Assert.Same(ip, Assert.Single(h.ViewModel.IpInstances));
        Assert.Equal("10.0.0.20", ip.AddressText);
        Assert.True(ip.IsDirty);
        Assert.Single(h.ViewModel.Workspace.Layout.IpInstances);
    }

    [Fact]
    public async Task Quit_is_only_questioned_while_a_network_change_runs()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi]);

        Assert.Null(h.ViewModel.QuitBlocker());
    }
}
