using System.Text.Json.Nodes;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// Phase 6.3.2-a1 — independent external widgets (supersedes the 6.3.2 DualModeTests: two presentation memories, compact
/// windows swapped on each shell switch). One live instance and ONE presentation per widget — docked in its zone, its own
/// window (detached, or recalled for a Workspace-assigned widget), or hidden — that the shell mode never changes. The
/// real window lifecycle (same HWND, no close / re-create, no activation, no move) is checked on Windows
/// (WINDOWS_VALIDATION.md §27); the view-model contract that drives it is tested here.
/// </summary>
public sealed class IndependentWidgetTests
{
    private static string Saved(Harness h) => h.Files.Files[Harness.SettingsPath];

    private static (bool Floating, bool Recalled, bool Hidden, bool Minimized, WindowBounds? Bounds, bool Pinned) Snapshot(HostedModule m) =>
        (m.IsFloating, m.IsRecalled, m.IsHidden, m.IsMinimized, m.Bounds, m.IsPinned);

    // ----- Shell transitions never touch external widgets -----------------------------------------------------------

    [Fact]
    public async Task Rapid_shell_transitions_leave_every_external_widget_exactly_as_it_is()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var vm = h.ViewModel;
        var docked = h.OpenWorkspaceWithFirstInstance(); // expanded: AP + Wi-Fi docked
        var detached = vm.AddIpInstance(Adapters.EthernetId, null)!;
        detached.DetachCommand.Execute(null);
        detached.Bounds = new WindowBounds(-1700, 120, 420, 300); // second monitor, negative coordinates
        detached.PinCommand.Execute(null);
        detached.AddressText = "10.0.0.20";
        var ap = vm.AccessPoint;
        ap.DetachCommand.Execute(null);
        ap.MinimizeCommand.Execute(null);
        var before = (Snapshot(detached), Snapshot(ap), Snapshot(docked));
        var activations = 0;
        detached.WindowActivationRequested += (_, _) => activations++;
        ap.WindowActivationRequested += (_, _) => activations++;
        var changes = 0;
        detached.PropertyChanged += (_, e) => changes += e.PropertyName == HostedModule.PresentationProperty ? 1 : 0;

        for (var i = 0; i < 6; i++)
        {
            vm.Launcher.ToggleWorkspaceCommand.Execute(null); // collapse / expand, rapidly
        }

        vm.IsLauncherVisible = false; // hidden in the tray…
        vm.RecallShellFromTray();     // …and recalled (compact)
        vm.ShowPulseWorkspace();

        Assert.Equal(before, (Snapshot(detached), Snapshot(ap), Snapshot(docked)));
        Assert.Equal(0, activations); // no focus taken by a mode switch
        Assert.Equal(0, changes);     // not even a transient presentation change (no hide / show / re-create)
        Assert.Equal("10.0.0.20", detached.AddressText);
        Assert.Contains(docked, vm.Workspace.RightModules); // docked: same zone, same order
        Assert.Equal(3, vm.OpenModules.Count);
    }

    [Fact]
    public async Task Collapsing_hides_only_the_docked_presentation_and_expanding_reveals_the_same_arrangement()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var vm = h.ViewModel;
        var first = h.OpenWorkspaceWithFirstInstance();
        var second = vm.AddIpInstance(Adapters.EthernetId, null)!; // docked after the first, same zone
        var topology = vm.Workspace.Layout.Topology;
        var order = vm.Workspace.RightModules.ToList();

        vm.IsWorkspaceVisible = false;
        Assert.False(first.IsVisiblyPresented); // out of sight with the work area…
        Assert.Equal(ModulePlacement.Docked, first.Placement); // …but still docked
        Assert.Equal(order, vm.Workspace.RightModules.ToList());

        vm.IsWorkspaceVisible = true;
        Assert.True(first.IsVisiblyPresented && second.IsVisiblyPresented);
        Assert.Equal(order, vm.Workspace.RightModules.ToList());
        Assert.Equal(topology, vm.Workspace.Layout.Topology); // never reset
    }

    // ----- Recall, hide, redock --------------------------------------------------------------------------------------

    [Fact]
    public async Task Compact_recall_floats_a_workspace_widget_which_stays_in_place_until_explicitly_redocked()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var vm = h.ViewModel;
        var ip = h.OpenWorkspaceWithFirstInstance();
        vm.IsWorkspaceVisible = false;

        vm.Launcher.Find(ip.Id)!.ActivateCommand.Execute(null); // recall from Pulse Dock: never expands
        Assert.False(vm.IsWorkspaceVisible);
        Assert.True(ip.IsWindowed);
        Assert.True(ip.IsRecalled);
        Assert.Equal(DockZone.Right, ip.Zone); // remembered Workspace destination

        vm.IsWorkspaceVisible = true; // expanding never converts a visible window
        Assert.True(ip.IsWindowed);
        Assert.DoesNotContain(ip, vm.Workspace.RightModules); // no duplicate docked visual, no placeholder
        vm.IsWorkspaceVisible = false;
        Assert.True(ip.IsWindowed);

        ip.DockCommand.Execute(null); // explicit redock: its remembered zone
        Assert.True(vm.IsWorkspaceVisible);
        Assert.Contains(ip, vm.Workspace.RightModules);
        Assert.False(ip.IsWindowed);
    }

    [Fact]
    public async Task A_detached_widget_always_shows_as_its_window_and_a_hidden_workspace_widget_returns_to_its_zone_when_expanded()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var vm = h.ViewModel;
        var assigned = h.OpenWorkspaceWithFirstInstance();
        var detached = vm.AddIpInstance(Adapters.EthernetId, null)!;
        detached.DetachCommand.Execute(null);

        vm.IsWorkspaceVisible = false;
        assigned.Show(); // recalled window
        vm.ToggleModule(assigned); // hidden
        vm.ToggleModule(detached); // hidden
        Assert.True(assigned.IsHidden && detached.IsHidden);

        vm.IsWorkspaceVisible = true;
        Assert.True(assigned.IsHidden); // hidden stays hidden across shell transitions
        vm.ToggleModule(assigned);
        vm.ToggleModule(detached);
        Assert.Contains(assigned, vm.Workspace.RightModules); // Workspace-assigned: its zone while expanded
        Assert.True(detached.IsWindowed);                     // detached: always its window until docked
        Assert.True(detached.IsDetached);
    }

    [Fact]
    public async Task Hide_minimize_and_close_stay_distinct_and_keep_draft_monitoring_and_safeguards()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var ip = h.ViewModel.AddIpInstance(Adapters.WifiId, null)!;
        ip.AddressText = "10.0.0.20";

        ip.Hide();
        Assert.Same(ip, Assert.Single(h.ViewModel.IpInstances)); // hidden ≠ closed
        Assert.False(ip.IsDisposed);
        Assert.Equal("10.0.0.20", ip.AddressText);
        Assert.Equal("Hidden", h.ViewModel.Launcher.Find(ip.Id)!.StateText);

        ip.Show();
        ip.MinimizeCommand.Execute(null);
        Assert.Equal("Minimized", h.ViewModel.Launcher.Find(ip.Id)!.StateText);
        Assert.False(ip.IsVisiblyPresented);

        h.ConfirmAnswer = false;
        ip.CloseCommand.Execute(null); // the draft safeguard still applies
        Assert.Single(h.ViewModel.IpInstances);
        h.ConfirmAnswer = true;
        ip.CloseCommand.Execute(null);
        Assert.Empty(h.ViewModel.IpInstances);
        Assert.Empty(h.ViewModel.Launcher.IpItems); // a closed instance is never reopened by a toggle
    }

    // ----- One desktop placement; persistence -------------------------------------------------------------------------

    [Fact]
    public async Task One_presentation_and_one_desktop_placement_survive_a_restart()
    {
        string saved;
        Guid assignedId, detachedId;
        await using (var first = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]))
        {
            var vm = first.ViewModel;
            vm.RestoreSession = true;
            var assigned = first.OpenWorkspaceWithFirstInstance();
            var detached = vm.AddIpInstance(Adapters.EthernetId, null)!;
            detached.DetachCommand.Execute(null);
            detached.Bounds = new WindowBounds(-1700, 120, 420, 300);
            vm.SaveModuleWindow(detached);
            detached.MinimizeCommand.Execute(null);
            vm.ShowPulseDock();
            assigned.Show(); // recalled while collapsed
            assigned.Bounds = new WindowBounds(200, 300, 360, 280);
            vm.SaveModuleWindow(assigned);
            assignedId = assigned.InstanceId;
            detachedId = detached.InstanceId;
            saved = Saved(first);
        }

        Assert.Null(JsonNode.Parse(saved)?["desktop"]?["compact"]); // no second memory is written any more
        await using var second = new Harness(saved, adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var a = second.ViewModel.IpInstances.Single(i => i.InstanceId == assignedId);
        var d = second.ViewModel.IpInstances.Single(i => i.InstanceId == detachedId);
        Assert.False(second.ViewModel.IsWorkspaceVisible);
        Assert.True(a.IsRecalled && a.IsWindowed);
        Assert.Equal(new WindowBounds(200, 300, 360, 280), a.Bounds);
        Assert.Equal(DockZone.Right, a.Zone);
        Assert.True(d.IsDetached && d.IsMinimized);
        Assert.Equal(new WindowBounds(-1700, 120, 420, 300), d.Bounds);
    }

    [Fact]
    public async Task Without_session_restore_nothing_opens_and_a_reopened_widget_is_shown_not_hidden()
    {
        string saved;
        await using (var first = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]))
        {
            first.ViewModel.IsLauncherPinned = true; // a desktop section is written (default policy: no session restore)
            var ip = first.ViewModel.AddIpInstance(Adapters.WifiId, null)!;
            ip.Hide();
            saved = Saved(first);
        }

        await using var second = new Harness(saved, adapters: [Adapters.Wifi, Adapters.Ethernet]);
        Assert.Empty(second.ViewModel.IpInstances);
        var reopened = second.ViewModel.AddIpInstance(Adapters.WifiId, null)!;
        Assert.False(reopened.IsHidden); // an explicit opening shows it
        Assert.True(reopened.IsWindowed); // compact: a recalled window
    }

    [Fact]
    public void Presentation_flags_round_trip_and_older_files_read_as_shown()
    {
        var ip = new IpInstanceLayout(Guid.NewGuid(), Adapters.WifiId, DockZone.Left, true, new WindowBounds(10, 20, 330, 400), true, "1.1.1.1")
        {
            Recalled = true,
            Minimized = true,
        };
        var hidden = new IpInstanceLayout(Guid.NewGuid(), Adapters.EthernetId, DockZone.Bottom, false, null, false, "9.9.9.9") { Hidden = true };
        var layout = WorkspaceLayout.Default with
        {
            IpInstances = new IpInstanceList([ip, hidden]),
            AccessPointFloating = true,
            AccessPointRecalled = true,
            AccessPointHidden = true,
        };
        var warnings = new List<string>();

        Assert.Equal(layout, WorkspaceLayout.FromJson(JsonNode.Parse(layout.ToJson().ToJsonString()), warnings));
        Assert.Empty(warnings);
        var plain = WorkspaceLayout.Default.ToJson().ToJsonString();
        Assert.DoesNotContain("recalled", plain, StringComparison.Ordinal); // flags written only when set
        Assert.DoesNotContain("hidden", plain, StringComparison.Ordinal);
    }

    // ----- Migration of the two 6.3.2 memories ------------------------------------------------------------------------

    private static string Json632(bool workspaceVisible, string compactWidgets) =>
        "{ \"schemaVersion\": 1,"
        + " \"workspace\": { \"version\": 2, \"modules\": ["
        + "   { \"id\": \"accessPoint\", \"zone\": \"left\", \"visible\": true, \"floating\": true,"
        + "     \"bounds\": { \"left\": 100, \"top\": 100, \"width\": 340, \"height\": 260 } },"
        + "   { \"id\": \"ipConfiguration\", \"instance\": \"4f9c1a52-31a8-4a65-9a3b-0c1d2e3f4a5b\", \"adapterId\": \""
        + Adapters.EthernetId.Replace("\"", string.Empty, StringComparison.Ordinal) + "\", \"zone\": \"right\" } ] },"
        + " \"desktop\": { \"version\": 2, \"launcherVisible\": true, \"workspaceVisible\": " + (workspaceVisible ? "true" : "false")
        + ", \"restoreSession\": true, \"restoreLayout\": true, \"compact\": { \"version\": 1, \"widgets\": { " + compactWidgets + " } } } }";

    private static string IpKey => DesktopLayout.IpKey(Adapters.EthernetId);

    [Fact]
    public async Task Migration_from_compact_last_keeps_what_was_on_screen_and_opens_nothing_else()
    {
        // 6.3.2, saved collapsed: the docked IP was shown in its compact window at 500,40; the detached AP was not shown.
        var json = Json632(workspaceVisible: false,
            "\"" + IpKey + "\": { \"visible\": true, \"minimized\": false, \"bounds\": { \"left\": 500, \"top\": 40, \"width\": 360, \"height\": 280 } },"
            + " \"accessPoint\": { \"visible\": false, \"bounds\": { \"left\": 900, \"top\": 40, \"width\": 340, \"height\": 260 } }");

        await using var h = new Harness(json, adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var ip = Assert.Single(h.ViewModel.IpInstances);
        var ap = h.ViewModel.AccessPoint;

        Assert.True(ip.IsRecalled && ip.IsWindowed);              // same window kept on screen…
        Assert.Equal(new WindowBounds(500, 40, 360, 280), ip.Bounds);
        Assert.Equal(DockZone.Right, ip.Zone);                     // …zone kept
        Assert.True(ap.IsDetached && ap.IsHidden);                 // detached but not on screen: no window appears
        Assert.Equal(new WindowBounds(100, 100, 340, 260), ap.Bounds); // its own (Workspace) bounds win; never invented
        Assert.Equal(DockTopology.Default, h.ViewModel.Workspace.Layout.Topology);

        var saved = JsonNode.Parse(Saved(h))!;
        Assert.Null(saved["desktop"]?["compact"]); // merged once: the second memory is gone…
        Assert.Contains(h.Files.Files.Keys, k => k.Contains("before-6.3.2-a1", StringComparison.Ordinal)); // …after a backup copy
    }

    [Fact]
    public async Task Migration_from_expanded_last_keeps_the_workspace_memory_and_takes_only_missing_bounds()
    {
        var json = Json632(workspaceVisible: true,
            "\"" + IpKey + "\": { \"visible\": true, \"minimized\": true, \"bounds\": { \"left\": 500, \"top\": 40, \"width\": 360, \"height\": 280 } }");

        await using var h = new Harness(json, adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var ip = Assert.Single(h.ViewModel.IpInstances);

        Assert.True(h.ViewModel.IsWorkspaceVisible);
        Assert.Contains(ip, h.ViewModel.Workspace.RightModules); // docked, as last displayed
        Assert.False(ip.IsWindowed);
        Assert.Equal(new WindowBounds(500, 40, 360, 280), ip.Bounds); // fallback desktop placement for a later recall
        Assert.True(h.ViewModel.AccessPoint.IsDetached && h.ViewModel.AccessPoint.IsWindowed);
    }

    [Fact]
    public void Migration_is_pure_deterministic_and_a_no_op_without_compact_memory()
    {
        var layout = WorkspaceLayout.Default with { AccessPointFloating = true, AccessPointBounds = new WindowBounds(1, 2, 300, 200) };
        var plain = DesktopLayout.Default;

        Assert.False(PresentationMigration.IsNeeded(plain));
        Assert.Equal((layout, plain), PresentationMigration.Migrate(layout, plain));

        var desktop = plain with
        {
            WorkspaceVisible = false,
            Compact = new Dictionary<string, CompactPresentation> { ["accessPoint"] = new(true, true, new WindowBounds(5, 6, 320, 240)) },
        };
        var once = PresentationMigration.Migrate(layout, desktop);
        var twice = PresentationMigration.Migrate(layout, desktop);
        Assert.Equal(once.Layout, twice.Layout);
        Assert.True(once.Layout.AccessPointFloating && !once.Layout.AccessPointRecalled && once.Layout.AccessPointMinimized);
        Assert.Equal(new WindowBounds(5, 6, 320, 240), once.Layout.AccessPointBounds);
        Assert.Empty(once.Desktop.Compact);
        Assert.False(PresentationMigration.IsNeeded(once.Desktop));
    }

    [Fact]
    public void Corrupt_compact_memory_falls_back_with_a_warning()
    {
        var warnings = new List<string>();
        var node = JsonNode.Parse("""{ "version": 2, "compact": { "version": 1, "widgets": [ 1, 2 ] } }""");

        var desktop = DesktopLayout.FromJson(node, warnings);

        Assert.Empty(desktop.Compact);
        Assert.Single(warnings);
    }

    [Fact]
    public async Task Configuration_reset_closes_instances_and_leaves_no_window()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var ip = h.ViewModel.AddIpInstance(Adapters.WifiId, null)!;
        Assert.True(ip.IsWindowed);
        h.ConfirmAnswers.Enqueue(true);

        await h.ViewModel.ResetToDefaultsAsync();

        Assert.Empty(h.ViewModel.IpInstances);
        Assert.False(h.ViewModel.Workspace.IsAccessPointOpen);
        Assert.False(h.ViewModel.IsWorkspaceVisible);
    }
}

/// <summary>Phase 6.3.2 — pure shell placement rules (collapse anchor, first compact placement, clamping).</summary>
public sealed class ShellPlacementTests
{
    private static readonly WindowBounds Primary = new(0, 0, 1920, 1040);   // taskbar at the bottom
    private static readonly WindowBounds Left = new(-2560, -200, 2560, 1400); // secondary on the left, negative coordinates

    [Fact]
    public void Collapse_lands_on_the_header_monitor_with_negative_coordinates()
    {
        var b = ShellPlacement.CollapseTo(-2560 + 12, -200 + 8, 520, 96, Left);

        Assert.Equal(new WindowBounds(-2548, -192, 520, 96), b);
    }

    [Fact]
    public void Collapse_is_clamped_inside_the_work_area_and_above_the_taskbar()
    {
        var b = ShellPlacement.CollapseTo(1800, 1030, 520, 96, Primary);

        Assert.Equal(1920 - 520, b.Left);
        Assert.Equal(1040 - 96, b.Top); // never under the taskbar
    }

    [Fact]
    public void First_compact_window_goes_just_below_the_dock()
    {
        var dock = new WindowBounds(700, 10, 520, 96);

        var b = ShellPlacement.BelowDock(dock, Primary, 440, 300, []);

        Assert.Equal(new WindowBounds(700, 10 + 96 + ShellPlacement.DockGap, 440, 300), b);
    }

    [Fact]
    public void Several_first_windows_cascade_instead_of_overlapping_exactly()
    {
        var dock = new WindowBounds(700, 10, 520, 96);
        var first = ShellPlacement.BelowDock(dock, Primary, 440, 300, []);

        var second = ShellPlacement.BelowDock(dock, Primary, 440, 300, [first]);
        var third = ShellPlacement.BelowDock(dock, Primary, 440, 300, [first, second]);

        Assert.NotEqual(first, second);
        Assert.NotEqual(second, third);
        Assert.Equal(first.Left + ShellPlacement.CascadeStep, second.Left);
    }

    [Fact]
    public void When_below_does_not_fit_the_window_goes_above_the_dock_on_the_same_monitor()
    {
        var dock = new WindowBounds(700, 960, 520, 70); // Dock at the bottom of the screen

        var b = ShellPlacement.BelowDock(dock, Primary, 440, 300, []);

        Assert.True(b.Top + b.Height <= dock.Top);
        Assert.True(b.Top >= Primary.Top);
    }

    [Fact]
    public void Remembered_bounds_from_a_removed_or_rescaled_monitor_are_pulled_into_a_work_area()
    {
        var gone = new WindowBounds(-3000, 500, 400, 300);

        var b = ShellPlacement.Clamp(gone, Primary);

        Assert.Equal(new WindowBounds(0, 500, 400, 300), b);
        Assert.Equal(new WindowBounds(100, 100, 400, 300), ShellPlacement.Clamp(new WindowBounds(100, 100, 400, 300), Primary)); // valid: kept
    }
}
