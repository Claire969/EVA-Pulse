using System.Text.Json.Nodes;
using EvaPulse.Core.AccessPoints;
using EvaPulse.Core.Models;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>Phase 6.1 refinement: palette, hide / show, collapsing zones, refresh setting.</summary>
public sealed class PaletteAndVisibilityTests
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
    public void Palette_tile_is_greyed_while_the_module_is_shown()
    {
        var (workspace, _, _) = Create();
        var tile = Assert.Single(workspace.Palette);

        Assert.Equal(WorkspaceLayout.AccessPointModuleId, tile.Id);
        Assert.False(tile.IsAvailable);
        Assert.False(tile.PlaceCommand.CanExecute(null));
        Assert.Contains("already", tile.ToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public void Hiding_frees_the_tile_and_showing_returns_to_the_last_zone()
    {
        var (workspace, module, saved) = Create(WorkspaceLayout.Default with { AccessPointZone = DockZone.Right });

        module.HideCommand.Execute(null);

        Assert.Empty(workspace.RightModules);
        Assert.True(workspace.Palette[0].IsAvailable);
        Assert.False(saved[^1].AccessPointVisible);
        Assert.Equal(DockZone.Right, saved[^1].AccessPointZone);
        Assert.True(workspace.IsEmpty);

        workspace.Palette[0].PlaceCommand.Execute(null);

        Assert.Same(module, Assert.Single(workspace.RightModules));
        Assert.False(workspace.Palette[0].IsAvailable);
        Assert.True(saved[^1].AccessPointVisible);
    }

    [Fact]
    public void Showing_twice_never_duplicates_the_module()
    {
        var (workspace, _, _) = Create();
        workspace.Show(WorkspaceLayout.AccessPointModuleId, DockZone.Left);
        workspace.Show(WorkspaceLayout.AccessPointModuleId, null);
        workspace.Move(WorkspaceLayout.AccessPointModuleId, DockZone.Bottom);

        Assert.Equal(1, workspace.LeftModules.Count + workspace.RightModules.Count + workspace.BottomModules.Count);
    }

    [Fact]
    public void Dropping_a_hidden_module_from_the_palette_places_it_in_that_zone()
    {
        var (workspace, _, _) = Create(WorkspaceLayout.Default with { AccessPointVisible = false });
        Assert.True(workspace.IsEmpty);

        workspace.Move(WorkspaceLayout.AccessPointModuleId, DockZone.Bottom);

        Assert.Single(workspace.BottomModules);
        Assert.Equal(DockZone.Bottom, workspace.Layout.AccessPointZone);
        Assert.True(workspace.Layout.AccessPointVisible);
    }

    [Fact]
    public void Zones_appear_as_drop_targets_while_placing_into_an_empty_workspace()
    {
        // Phase 6.3 (superseded): drawn zones are not collapsed one by one; an empty workspace shows its zones while a
        // module is being placed.
        var (workspace, _, _) = Create(WorkspaceLayout.Default with { AccessPointVisible = false });
        Assert.False(workspace.ZonesVisible);

        workspace.IsPlacing = true;
        Assert.True(workspace.ZonesVisible);
        Assert.False(workspace.IsEmpty);

        workspace.IsPlacing = false;
        Assert.False(workspace.ZonesVisible);
    }

    [Fact]
    public void Refresh_setting_is_part_of_the_layout()
    {
        var (_, module, saved) = Create();
        Assert.Equal(2, module.RefreshSeconds);
        Assert.False(module.Refresh2Command.CanExecute(null));

        module.Refresh5Command.Execute(null);
        Assert.Equal(5, module.RefreshSeconds);
        Assert.Equal(5, saved[^1].AccessPointRefreshSeconds);

        module.RefreshSeconds = 3; // not an allowed value: ignored
        Assert.Equal(5, module.RefreshSeconds);
    }

    [Fact]
    public void Reset_layout_never_reopens_a_closed_module()
    {
        // Phase 6.3 (superseded): layout edits never open closed widgets nor change module options.
        var (workspace, module, _) = Create(WorkspaceLayout.Default with { AccessPointVisible = false, AccessPointRefreshSeconds = 10 });

        workspace.ResetLayoutCommand.Execute(null);

        Assert.False(workspace.Layout.AccessPointVisible);
        Assert.Empty(workspace.LeftModules);
        Assert.Equal(10, module.RefreshSeconds);
    }

    [Fact]
    public void Visibility_and_refresh_round_trip_and_bad_values_are_reported()
    {
        var layout = WorkspaceLayout.Default with { AccessPointVisible = false, AccessPointRefreshSeconds = 10 };
        var warnings = new List<string>();
        Assert.Equal(layout, WorkspaceLayout.FromJson(JsonNode.Parse(layout.ToJson().ToJsonString()), warnings));
        Assert.Empty(warnings);

        var bad = WorkspaceLayout.FromJson(JsonNode.Parse("""{ "modules": [ { "id": "accessPoint", "refreshSeconds": 3, "visible": "maybe" } ] }"""), warnings);
        Assert.Equal(2, bad.AccessPointRefreshSeconds);
        Assert.True(bad.AccessPointVisible);
        Assert.Single(warnings);
    }
}

/// <summary>Read-cycle strip and AP History rows.</summary>
public sealed class ReadCycleAndHistoryTests
{
    private readonly ManualTime _time = new();
    private readonly AccessPointDirectory _directory = new(Ap.Vendors());

    private AccessPointModuleViewModel Module() => new(_directory, WorkspaceLayout.Default, _time);

    [Fact]
    public void Read_cycle_progress_is_clamped_and_states_are_explained()
    {
        var module = Module();

        module.SetReadCycle(1.7, ReadCycleState.Waiting, null);
        Assert.Equal(1, module.ReadProgress);
        Assert.Contains("none yet", module.ReadStateText, StringComparison.Ordinal);

        module.SetReadCycle(0.5, ReadCycleState.Error, _time.Now);
        Assert.Equal(ReadCycleState.Error, module.ReadState);
        Assert.Contains("failed", module.ReadStateText, StringComparison.Ordinal);

        module.SetReadCycle(0, ReadCycleState.Stale, _time.Now);
        Assert.Contains("out of date", module.ReadStateText, StringComparison.Ordinal);
    }

    [Fact]
    public void History_counts_visits_and_keeps_measured_and_estimated_rssi_apart()
    {
        var module = Module();
        module.Update(Ap.Connected(Ap.RuckusA, rssi: Reading<int>.Measured(-60)), true);
        _time.Now += TimeSpan.FromSeconds(2);
        module.Update(Ap.Connected(Ap.RuckusA, rssi: Reading<int>.Measured(-70)), true);
        _time.Now += TimeSpan.FromSeconds(2);
        module.Update(Ap.Connected(Ap.RuckusB, rssi: Reading<int>.Estimated(-55, "From quality")), true);
        _time.Now += TimeSpan.FromSeconds(2);
        module.Update(Ap.Connected(Ap.RuckusB, rssi: Reading<int>.Unavailable("none")), true);
        _time.Now += TimeSpan.FromSeconds(2);
        module.Update(Ap.Connected(Ap.RuckusA, rssi: Reading<int>.Measured(-65)), true);

        Assert.Equal(2, module.HistoryRows.Count);
        var a = module.HistoryRows.Single(r => r.Bssid == Ap.RuckusA);
        var b = module.HistoryRows.Single(r => r.Bssid == Ap.RuckusB);

        Assert.Equal(2, a.Associations); // initial + back from B
        Assert.Equal("-60 dBm", a.Strongest);
        Assert.Equal("-65.0 dBm", a.Mean); // (-60 - 70 - 65) / 3
        Assert.True(a.IsCurrent);
        Assert.Equal("Ruckus AP 01", a.Name);
        Assert.Equal("5 GHz · ch 36", a.BandChannel);

        Assert.Equal(1, b.Associations);
        Assert.Equal("-55 dBm est.", b.Strongest);
        Assert.Equal("-55.0 dBm est.", b.Mean);
        Assert.Contains("1 missing", b.Reads, StringComparison.Ordinal);
        Assert.False(b.IsCurrent);
        Assert.Equal(2, module.ApChanges);
    }

    [Fact]
    public void Disconnection_clears_the_current_marker()
    {
        var module = Module();
        module.Update(Ap.Connected(Ap.RuckusA), true);
        module.Update(Ap.NotConnected(), true);

        Assert.False(Assert.Single(module.HistoryRows).IsCurrent);
    }

    [Fact]
    public void Renaming_from_the_history_updates_rows_and_module()
    {
        var module = Module();
        var saves = 0;
        module.DirectoryChanged += (_, _) => saves++;
        module.Update(Ap.Connected(Ap.RuckusA), true);
        saves = 0;

        Assert.True(module.Rename(Ap.RuckusA, "Foyer"));
        Assert.Equal("Foyer", module.DisplayName);
        Assert.Equal("Foyer", Assert.Single(module.HistoryRows).Name);
        Assert.Equal(1, saves);

        Assert.True(module.Rename(Ap.RuckusA, "Ruckus AP 01")); // typing the automatic name restores it
        Assert.Null(_directory.Find(Ap.RuckusA)!.Alias);
        Assert.False(module.Rename(Ap.RuckusA, "Ruckus AP 01"));
    }

    [Fact]
    public void Adapter_change_clears_the_session_history_but_not_the_aliases()
    {
        var module = Module();
        module.Update(Ap.Connected(Ap.RuckusA), true);
        module.Rename(Ap.RuckusA, "Foyer");
        module.ResetTracking();

        Assert.Empty(module.HistoryRows);
        Assert.Equal("Foyer", _directory.Find(Ap.RuckusA)!.DisplayName);
    }

    [Fact]
    public void Manufacturer_is_shown_only_when_the_name_does_not_contain_it()
    {
        var module = Module();
        module.Update(Ap.Connected(Ap.RuckusA), true);
        Assert.False(module.ShowManufacturer); // "Ruckus AP 01"

        module.Rename(Ap.RuckusA, "Stage left");
        Assert.True(module.ShowManufacturer);
    }

    [Fact]
    public void Notification_carries_time_and_change_number()
    {
        var module = Module();
        module.Update(Ap.Connected(Ap.RuckusA), true);
        module.Update(Ap.Connected(Ap.RuckusB), true);

        Assert.EndsWith("AP change #1", module.NotificationTime, StringComparison.Ordinal);
    }
}

/// <summary>Wi-Fi read cadence through the main view model.</summary>
[Collection(ViewModelCollection.Name)]
public sealed class WifiCadenceTests
{
    [Fact]
    public async Task Cadence_change_is_saved_without_restarting_monitoring()
    {
        await using var h = new Harness();
        await h.ViewModel.StartCommand.ExecuteAsync();
        Assert.True(await h.TickUntil(vm => vm.Gateway!.Health == "Responding"));
        var contexts = h.ViewModel.Engine.GetSnapshot().Probes[ProbeKind.Gateway].ContextsStarted;

        h.ViewModel.AccessPoint.Refresh10Command.Execute(null);
        h.ViewModel.Tick();

        Assert.Equal(TimeSpan.FromSeconds(10), h.ViewModel.WifiInterval);
        Assert.True(h.ViewModel.IsRunning);
        Assert.Equal(contexts, h.ViewModel.Engine.GetSnapshot().Probes[ProbeKind.Gateway].ContextsStarted);
        Assert.Contains("\"refreshSeconds\": 10", h.Files.Files[Harness.SettingsPath], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reads_follow_the_cadence_and_never_overlap()
    {
        var wifi = new ScriptedWifi { Answer = Ap.Connected(Ap.RuckusA) };
        await using var h = new Harness(wifi: wifi);

        // 2 s cadence; the harness clock advances 100 ms per tick: 30 ticks = 3 s → 2 reads (t=0 and t=2 s).
        for (var i = 0; i < 30; i++)
        {
            await h.TickUntil(_ => true, timeoutMs: 50);
            await Task.Delay(5);
        }

        Assert.InRange(wifi.Reads, 1, 3);
        Assert.True(await h.TickUntil(vm => vm.AccessPoint.ReadState == ReadCycleState.Waiting));
        Assert.True(h.ViewModel.AccessPoint.IsConnected);
        Assert.Equal("Unknown AP 01", h.ViewModel.AccessPoint.DisplayName); // no manufacturer database in the harness
    }

    [Fact]
    public async Task Failed_read_is_shown_as_an_error_not_as_a_sample()
    {
        var wifi = new ScriptedWifi { Answer = Ap.Connected(Ap.RuckusA) };
        await using var h = new Harness(wifi: wifi);
        Assert.True(await h.TickUntil(vm => vm.AccessPoint.IsConnected));
        var quality = h.ViewModel.AccessPoint.Quality;

        wifi.Fail = true;
        Assert.True(await h.TickUntil(vm => vm.AccessPoint.ReadState == ReadCycleState.Error));
        Assert.Equal(quality, h.ViewModel.AccessPoint.Quality); // last good values kept, not replaced

        wifi.Fail = false;
        Assert.True(await h.TickUntil(vm => vm.AccessPoint.ReadState == ReadCycleState.Waiting));
    }
}
