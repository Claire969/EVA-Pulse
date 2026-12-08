using System.Text.Json.Nodes;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Pulsator;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// 6.5-r2 — the common module window and persistence contract: one state (presentation, pin, bounds) for every module,
/// the existing JSON keys (old files read unchanged, new files readable by the previous version), normalisation of
/// window-only modules, versioned module state with a backup before newer state is rewritten, and the Access Point / IP
/// layouts unchanged by the migration.
/// </summary>
public sealed class ModuleWindowStateTests
{
    private static readonly WindowBounds Somewhere = new(120, 80, 420, 360);

    private static ModuleWindowState RoundTrip(ModuleWindowState state) =>
        ModuleWindowState.ReadFrom((JsonObject)JsonNode.Parse(state.WriteTo(new JsonObject()).ToJsonString())!, ModuleWindowState.Docked, out _);

    [Theory]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, false, false, true, true)]
    [InlineData(true, true, false, false, false)]
    [InlineData(true, false, true, false, true)]
    [InlineData(false, false, true, false, false)]
    public void Every_state_round_trips(bool floating, bool recalled, bool hidden, bool minimized, bool pinned)
    {
        var state = new ModuleWindowState(floating, recalled, hidden, minimized, pinned, Somewhere);
        Assert.Equal(state, RoundTrip(state));
        Assert.Equal(state with { Bounds = null }, RoundTrip(state with { Bounds = null }));
    }

    [Fact]
    public void Optional_flags_are_written_only_when_set_with_the_existing_keys()
    {
        var plain = ModuleWindowState.Window.WriteTo(new JsonObject()).ToJsonString();
        Assert.Contains("\"floating\":true", plain, StringComparison.Ordinal);
        Assert.Contains("\"pinned\":false", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("minimized", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("recalled", plain, StringComparison.Ordinal);

        // Rewriting a node clears flags that are no longer set.
        var node = new ModuleWindowState(true, false, true, false, true, Somewhere).WriteTo(new JsonObject());
        ModuleWindowState.Window.WriteTo(node);
        Assert.Null(node["hidden"]);
        Assert.Null(node["bounds"]);
    }

    [Fact]
    public void Absent_keys_keep_the_fallback_and_wrong_types_are_reported_without_losing_the_rest()
    {
        var legacy = (JsonObject)JsonNode.Parse("""{ "pinned": true, "hidden": true }""")!;
        var state = ModuleWindowState.ReadFrom(legacy, ModuleWindowState.Window, out var invalid);
        Assert.False(invalid);
        Assert.Equal(new ModuleWindowState(true, false, true, false, true, null), state);

        var bad = (JsonObject)JsonNode.Parse("""{ "floating": "yes", "pinned": true, "bounds": { "left": 1, "top": 2, "width": 300, "height": 200 } }""")!;
        state = ModuleWindowState.ReadFrom(bad, ModuleWindowState.Docked, out invalid);
        Assert.True(invalid);
        Assert.False(state.Floating);
        Assert.True(state.Pinned);
        Assert.Equal(new WindowBounds(1, 2, 300, 200), state.Bounds);

        Assert.Equal(ModuleWindowState.Window, ModuleWindowState.ReadFrom(null, ModuleWindowState.Window, out _));
    }

    [Fact]
    public void Normalisation_keeps_hidden_minimised_and_closed_distinct_and_window_only_modules_detached()
    {
        // Minimised only for a shown window; recalled only for a window.
        Assert.False(new ModuleWindowState(true, false, true, true, false, null).Normalized(true).Minimized);
        Assert.False(new ModuleWindowState(false, true, false, true, false, null).Normalized(true).Recalled);
        Assert.False(new ModuleWindowState(false, true, false, true, false, null).Normalized(true).Minimized);
        Assert.True(new ModuleWindowState(true, false, false, true, false, null).Normalized(true).Minimized);

        // A module that cannot dock is always a genuinely detached window.
        var windowOnly = new ModuleWindowState(false, true, false, false, true, Somewhere).Normalized(supportsDocking: false);
        Assert.True(windowOnly.Floating);
        Assert.False(windowOnly.Recalled);
        Assert.True(windowOnly.Pinned);
        Assert.Equal(Somewhere, windowOnly.Bounds);

        // Reopening (closed → open) shows it again where it was.
        var reopened = new ModuleWindowState(true, false, true, true, true, Somewhere).Reopened();
        Assert.False(reopened.Hidden);
        Assert.False(reopened.Minimized);
        Assert.True(reopened.Pinned);
    }

    [Fact]
    public void State_version_is_explicit()
    {
        Assert.Equal(0, ModuleStateVersion.Of(new JsonObject()));
        Assert.Equal(0, ModuleStateVersion.Of(null));
        Assert.Equal(ModuleStateVersion.Current, ModuleStateVersion.Of(ModuleStateVersion.Stamp(new JsonObject())));
        Assert.Equal(-1, ModuleStateVersion.Of((JsonObject)JsonNode.Parse("""{ "stateVersion": "x" }""")!));
        Assert.True(ModuleStateVersion.IsNewer((JsonObject)JsonNode.Parse("""{ "stateVersion": 99 }""")!));
        Assert.False(ModuleStateVersion.IsNewer(new JsonObject()));
    }

    [Fact]
    public void A_hosted_module_captures_and_restores_its_window_state()
    {
        var world = new IpWorld();
        var vm = world.Create(Adapters.EthernetId);
        var state = new ModuleWindowState(true, false, false, true, true, Somewhere);

        vm.ApplyWindowState(state);

        // r5.2: a module that offers Simple/Advanced also records its mode (a new instance is Simple).
        Assert.Equal(state with { Mode = ModulePresentationMode.Simple }, vm.WindowState);
        Assert.True(vm.IsMinimized);
        Assert.False(vm.IsDockedPresentation);
        vm.ApplyWindowState(ModuleWindowState.Docked);
        Assert.True(vm.IsDockedPresentation);
        Assert.False(vm.IsPinned);
        Assert.Equal(0, world.PingCalls); // restoring a presentation never sends anything
        vm.Dispose();
    }

    [Fact]
    public void Access_point_and_ip_layouts_keep_their_json_through_the_contract()
    {
        var ip = new IpInstanceLayout(Guid.NewGuid(), Adapters.EthernetId, DockZone.Left, true, Somewhere, true, "9.9.9.9") { Minimized = true };
        var layout = WorkspaceLayout.Default with
        {
            AccessPointFloating = true,
            AccessPointRecalled = true,
            AccessPointPinned = true,
            AccessPointBounds = Somewhere,
            IpInstances = new IpInstanceList([ip]),
        };

        Assert.Equal(ip, ip.WithWindowState(ip.WindowState));
        Assert.Equal(layout, layout.WithAccessPointWindowState(layout.AccessPointWindowState));
        Assert.Equal(layout.ToJson().ToJsonString(), layout.WithAccessPointWindowState(layout.AccessPointWindowState).ToJson().ToJsonString());
        Assert.Equal(new ModuleWindowState(true, false, false, true, true, Somewhere), ip.WindowState);
    }

    [Fact]
    public async Task A_6_5_m1_pulsator_entry_is_read_as_before_and_rewritten_with_the_contract()
    {
        await using var core = new EvaPulse.Core.Pulse.PulseCore(new FakeClock(), new ManualTime(), new EvaPulse.Core.Pulse.PulseCoreOptions { ManualScheduling = true });
        var services = new PulsatorServices { Pulse = core, Adapters = () => [Adapters.Ethernet, Adapters.Wifi] };
        var id = Guid.NewGuid();
        var legacy = JsonNode.Parse($$"""
            { "id": "{{id:N}}", "adapterId": "{{Adapters.EthernetId}}", "pinned": true, "hidden": true,
              "bounds": { "left": 120, "top": 80, "width": 420, "height": 360 }, "slots": [] }
            """);

        var restored = PulsatorViewModel.FromJson(legacy, services)!;

        Assert.True(restored.IsFloating);
        Assert.True(restored.IsHidden);
        Assert.True(restored.IsPinned);
        Assert.Equal(Somewhere, restored.Bounds);
        Assert.Equal(PulsatorRunState.Stopped, restored.RunState);

        restored.ApplyWindowState(restored.WindowState with { Hidden = false, Minimized = true });
        var saved = restored.ToJson();
        Assert.Equal(ModuleStateVersion.Current, ModuleStateVersion.Of(saved));
        Assert.True(saved["floating"]!.GetValue<bool>());
        var again = PulsatorViewModel.FromJson(JsonNode.Parse(saved.ToJsonString()), services)!;
        Assert.Equal(restored.WindowState, again.WindowState);
        Assert.True(again.IsMinimized);
        restored.Dispose();
        again.Dispose();
    }

    [Fact]
    public async Task The_probe_launcher_keeps_its_pin_and_bounds_and_is_closed_at_every_launch()
    {
        string file;
        await using (var first = new Harness())
        {
            var vm = first.ViewModel;
            vm.ToggleProbeLauncherCommand.Execute(null);
            vm.ProbeLauncher.Bounds = Somewhere;
            vm.ProbeLauncher.IsPinned = true; // saved on change
            file = first.Files.Files[Harness.SettingsPath];
        }

        var section = (JsonObject)JsonNode.Parse(file)![EvaPulse.Presentation.MainViewModel.ProbeLauncherSection]!;
        Assert.Equal(ModuleStateVersion.Current, ModuleStateVersion.Of(section));
        Assert.Null(section["hidden"]); // its open state is never saved

        await using var second = new Harness(file);
        Assert.False(second.ViewModel.IsProbeLauncherOpen);
        Assert.True(second.ViewModel.ProbeLauncher.IsPinned);
        Assert.Equal(Somewhere, second.ViewModel.ProbeLauncher.Bounds);
        Assert.True(second.ViewModel.ProbeLauncher.IsHidden);
    }

    [Fact]
    public async Task Module_state_from_a_newer_version_is_backed_up_once_before_it_is_rewritten()
    {
        string file;
        await using (var first = new Harness())
        {
            first.ViewModel.AddPulsatorCommand.Execute(null);
            file = first.Files.Files[Harness.SettingsPath];
        }

        var root = JsonNode.Parse(file)!.AsObject();
        var entry = root[EvaPulse.Presentation.MainViewModel.PulsatorsSection]!.AsArray()[0]!.AsObject();
        entry[ModuleStateVersion.Key] = 99;
        entry["futureOption"] = "kept in the backup";

        await using var second = new Harness(root.ToJsonString());
        Assert.Single(second.ViewModel.Pulsators); // read for the keys this build knows

        second.ViewModel.Pulsators[0].IsPinned = !second.ViewModel.Pulsators[0].IsPinned; // first write over it
        second.ViewModel.Pulsators[0].IsPinned = !second.ViewModel.Pulsators[0].IsPinned;

        var backups = second.Files.Files.Where(f => f.Key.Contains("before-6.5-r2-module-state", StringComparison.Ordinal)).ToList();
        Assert.Single(backups); // once, before the first rewrite
        Assert.Contains("kept in the backup", backups[0].Value, StringComparison.Ordinal);
    }
}
