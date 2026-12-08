using System.Text.Json.Nodes;
using EvaPulse.Core.AccessPoints;
using EvaPulse.Core.Models;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

internal sealed class ManualTime : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 11, 26, 14, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}

internal static class Ap
{
    public const string RuckusA = "00:11:22:00:00:01";
    public const string RuckusB = "00:11:22:00:00:02";

    public static MacVendorDatabase Vendors() => MacVendorDatabase.FromIeeeCsv(
        [new StringReader("Registry,Assignment,Organization Name,Organization Address\nMA-L,001122,Ruckus Wireless,Somewhere\n")],
        "test", out _);

    public static WifiInfo Connected(string bssid, int quality = 80, Reading<int>? rssi = null) => new()
    {
        Status = WifiStatus.Connected,
        Ssid = Reading<string>.Measured("EventNet"),
        Bssid = Reading<string>.Measured(bssid),
        SignalQualityPercent = Reading<int>.Measured(quality),
        RssiDbm = rssi ?? Reading<int>.Measured(-58),
        Channel = Reading<int>.Measured(36),
        Band = Reading<WifiBand>.Measured(WifiBand.Band5GHz),
    };

    public static WifiInfo NotConnected() => WifiInfo.Unavailable(WifiStatus.NotConnected, "Not connected");
}

public sealed class WorkspaceLayoutTests
{
    [Fact]
    public void Default_layout_puts_the_access_point_left_with_a_bar_and_no_sound()
    {
        var layout = WorkspaceLayout.FromJson(null, new List<string>());
        Assert.Equal(WorkspaceLayout.Default, layout);
        Assert.Equal(DockZone.Left, layout.AccessPointZone);
        Assert.Equal(SignalStyle.Bar, layout.AccessPointStyle);
        Assert.False(layout.AccessPointSound);
    }

    [Fact]
    public void Layout_round_trips_through_json()
    {
        var layout = new WorkspaceLayout
        {
            Topology = DockTopology.Classic(0.35, 0.6), // Phase 6.3: shares are now a topology
            AccessPointZone = DockZone.Bottom,
            AccessPointStyle = SignalStyle.Gauge,
            AccessPointSound = true,
        };
        var warnings = new List<string>();

        var restored = WorkspaceLayout.FromJson(JsonNode.Parse(layout.ToJson().ToJsonString()), warnings);

        Assert.Equal(layout, restored);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Extreme_sizes_are_clamped_so_no_zone_disappears()
    {
        // Phase 6.3: a version 1 file (two shares) is migrated to the same three zones, clamped as before.
        var warnings = new List<string>();
        var layout = WorkspaceLayout.FromJson(JsonNode.Parse("""{ "leftFraction": 0.01, "topFraction": 3 }"""), warnings);

        Assert.Equal(0.15, layout.Topology.RectOf(DockZone.Left)!.Value.Width, 4);
        Assert.Equal(0.85, layout.Topology.RectOf(DockZone.Left)!.Value.Height, 4);
        Assert.Single(warnings);
    }

    [Fact]
    public void Invalid_values_fall_back_to_defaults_with_a_warning()
    {
        var warnings = new List<string>();
        var layout = WorkspaceLayout.FromJson(JsonNode.Parse("""
            { "leftFraction": "wide", "modules": [ { "id": "accessPoint", "zone": "ceiling", "style": "sparkles", "sound": "loud" } ] }
            """), warnings);

        Assert.Equal(WorkspaceLayout.Default, layout);
        Assert.Single(warnings);
    }

    [Fact]
    public void Unknown_modules_from_later_versions_are_ignored_silently()
    {
        var warnings = new List<string>();
        var layout = WorkspaceLayout.FromJson(JsonNode.Parse("""{ "modules": [ { "id": "spectrum", "zone": "right" } ] }"""), warnings);

        Assert.Equal(WorkspaceLayout.Default, layout);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Section_that_is_not_an_object_gives_the_default_layout()
    {
        var warnings = new List<string>();
        Assert.Equal(WorkspaceLayout.Default, WorkspaceLayout.FromJson(JsonValue.Create("x"), warnings));
        Assert.Single(warnings);
    }
}

public sealed class WorkspaceViewModelTests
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
    public void Module_starts_in_its_saved_zone()
    {
        var (workspace, module, _) = Create(WorkspaceLayout.Default with { AccessPointZone = DockZone.Right });

        Assert.Empty(workspace.LeftModules);
        Assert.Same(module, Assert.Single(workspace.RightModules));
        Assert.Empty(workspace.BottomModules);
        Assert.Equal(DockZone.Right, module.Zone);
    }

    [Fact]
    public void Moving_a_module_changes_its_zone_and_saves_the_layout()
    {
        var (workspace, module, saved) = Create();

        // Phase 6.3: "Move to zone" lists the zones of the current topology.
        module.ZoneChoices.Single(c => c.Zone == DockZone.Bottom).Command.Execute(null);

        Assert.Empty(workspace.LeftModules);
        Assert.Single(workspace.BottomModules);
        Assert.Equal(DockZone.Bottom, Assert.Single(saved).AccessPointZone);
        Assert.False(module.ZoneChoices.Single(c => c.Zone == DockZone.Bottom).Command.CanExecute(null));
        Assert.True(module.ZoneChoices.Single(c => c.Zone == DockZone.Left).Command.CanExecute(null));
        Assert.Equal(3, module.ZoneChoices.Count);
    }

    [Fact]
    public void Dropping_on_the_current_zone_changes_nothing()
    {
        var (workspace, _, saved) = Create();
        workspace.Move(WorkspaceLayout.AccessPointModuleId, DockZone.Left);
        workspace.Move("unknown-module", DockZone.Right);
        Assert.Empty(saved);
    }

    [Fact]
    public void Sizes_are_clamped_and_tiny_changes_ignored()
    {
        // Phase 6.3: separators stop where a zone would get below the minimum share.
        var (workspace, _, saved) = Create();
        var vertical = workspace.Layout.Topology.Separators.Single(s => s.Axis == SeparatorAxis.Vertical);

        workspace.BeginResize(vertical.Id);
        workspace.PreviewResize(0.0);
        workspace.EndResize(commit: true);
        Assert.Equal(DockTopology.MinimumZoneShare, workspace.Layout.Topology.RectOf(DockZone.Left)!.Value.Width, 3);
        Assert.Single(saved);

        workspace.BeginResize(vertical.Id);
        workspace.PreviewResize(workspace.Layout.Topology.RectOf(DockZone.Left)!.Value.Width + 0.00001);
        workspace.EndResize(commit: true);
        Assert.Single(saved);
    }

    [Fact]
    public void Style_and_sound_are_part_of_the_layout()
    {
        var (_, module, saved) = Create();

        module.UseGaugeCommand.Execute(null);
        module.ToggleSoundCommand.Execute(null);

        Assert.True(module.IsGauge);
        Assert.Equal(SignalStyle.Gauge, saved[^1].AccessPointStyle);
        Assert.True(saved[^1].AccessPointSound);
    }

    [Fact]
    public void Reset_restores_the_default_zones_and_keeps_modules_and_options()
    {
        // Phase 6.3 (superseded): Reset layout is a layout edit — default zones only. It keeps the module in its zone
        // when that zone exists, and no longer resets module options (Reset to defaults… in the main menu does).
        var (workspace, module, _) = Create(new WorkspaceLayout
        {
            Topology = DockTopology.Classic(0.2, 0.5),
            AccessPointZone = DockZone.Bottom,
            AccessPointStyle = SignalStyle.Gauge,
            AccessPointSound = true,
        });

        workspace.ResetLayoutCommand.Execute(null);

        Assert.Equal(DockTopology.Default, workspace.Layout.Topology);
        Assert.Single(workspace.BottomModules);
        Assert.Equal(SignalStyle.Gauge, module.Style);
        Assert.True(module.SoundEnabled);
    }
}

public sealed class AccessPointModuleViewModelTests
{
    private readonly ManualTime _time = new();
    private readonly AccessPointDirectory _directory = new(Ap.Vendors());

    private AccessPointModuleViewModel Module() => new(_directory, WorkspaceLayout.Default, _time);

    [Fact]
    public void Connected_access_point_is_identified_and_measured()
    {
        var module = Module();
        module.Update(Ap.Connected(Ap.RuckusA, quality: 82), isWifiAdapter: true);

        Assert.True(module.IsConnected);
        Assert.Null(module.StatusText);
        Assert.Equal("Ruckus AP 01", module.DisplayName);
        Assert.Equal("Ruckus", module.Manufacturer);
        Assert.Contains("Ruckus Wireless", module.ManufacturerNote, StringComparison.Ordinal);
        Assert.Equal("00:11:22:00:00:01", module.Bssid);
        Assert.Equal("EventNet", module.Ssid);
        Assert.Equal(82d, module.Quality);
        Assert.Equal("82 %", module.QualityText);
        Assert.Equal(SignalLevel.Good, module.Level);
        Assert.Equal("-58 dBm", module.RssiText);
        Assert.Null(module.RssiBadge);
        Assert.Equal("5 GHz · ch 36", module.BandChannel);
    }

    [Fact]
    public void Estimated_rssi_is_labelled()
    {
        var module = Module();
        module.Update(Ap.Connected(Ap.RuckusA, rssi: Reading<int>.Estimated(-60, "From signal quality")), true);

        Assert.Equal("-60 dBm", module.RssiText);
        Assert.Equal("estimated", module.RssiBadge);
    }

    [Theory]
    [InlineData(100, SignalLevel.Good)]
    [InlineData(70, SignalLevel.Good)]
    [InlineData(69, SignalLevel.Fair)]
    [InlineData(40, SignalLevel.Fair)]
    [InlineData(39, SignalLevel.Poor)]
    [InlineData(0, SignalLevel.Poor)]
    public void Signal_levels(int quality, SignalLevel expected) => Assert.Equal(expected, AccessPointModuleViewModel.LevelOf(quality));

    [Fact]
    public void Nothing_is_invented_when_there_is_no_connection()
    {
        var module = Module();
        module.Update(Ap.NotConnected(), true);

        Assert.False(module.IsConnected);
        Assert.Null(module.Quality);
        Assert.Equal(SignalLevel.None, module.Level);
        Assert.Equal("—", module.Bssid);
        Assert.NotNull(module.StatusText);

        // r5.2.1: the AP reads its own Wi-Fi source; with none, it says so (no longer "the monitored adapter is not Wi-Fi").
        module.Update(null, isWifiAdapter: false);
        Assert.Equal("No Wi-Fi adapter is present.", module.StatusText);
        Assert.False(module.IsConnected);
    }

    [Fact]
    public void Initial_association_shows_no_notification()
    {
        var module = Module();
        module.Update(Ap.Connected(Ap.RuckusA), true);

        Assert.Null(module.Notification);
        Assert.Equal(0, module.ApChanges);
    }

    [Fact]
    public void Ap_change_is_notified_for_five_seconds_and_counted()
    {
        var module = Module();
        var changes = new List<AccessPointChange>();
        module.ApChanged += (_, c) => changes.Add(c);
        module.Update(Ap.Connected(Ap.RuckusA), true);
        _directory.SetAlias(Ap.RuckusA, "Stage left");

        _time.Now += TimeSpan.FromSeconds(1);
        module.Update(Ap.Connected(Ap.RuckusB), true);

        Assert.Equal("AP change: Stage left → Ruckus AP 02", module.Notification);
        Assert.Equal(1, module.ApChanges);
        Assert.Equal("1", module.ApChangesText);
        Assert.Equal("Ruckus AP 02", module.DisplayName);
        Assert.Contains(changes, c => c.Kind == AccessPointChangeKind.Roamed);

        _time.Now += TimeSpan.FromSeconds(4);
        module.Tick();
        Assert.NotNull(module.Notification);
        _time.Now += TimeSpan.FromSeconds(1.1);
        module.Tick();
        Assert.Null(module.Notification);
    }

    [Fact]
    public void Missing_wifi_details_are_not_a_disconnection()
    {
        var module = Module();
        module.Update(Ap.Connected(Ap.RuckusA), true);
        module.Update(WifiInfo.Unavailable(WifiStatus.AccessDenied, "Location services are off"), true);
        module.Update(Ap.Connected(Ap.RuckusA), true);

        Assert.Equal(0, module.ApChanges);
        Assert.Null(module.Notification);
    }

    [Fact]
    public void Reconnection_to_another_ap_is_reported_as_such()
    {
        var module = Module();
        module.Update(Ap.Connected(Ap.RuckusA), true);
        module.Update(Ap.NotConnected(), true);
        module.Update(Ap.Connected(Ap.RuckusB), true);

        Assert.StartsWith("Reconnected to another AP", module.Notification, StringComparison.Ordinal);
        Assert.Equal(1, module.ApChanges);
    }

    [Fact]
    public void Renaming_keeps_the_bssid_and_the_automatic_name()
    {
        var module = Module();
        var saves = 0;
        module.DirectoryChanged += (_, _) => saves++;
        module.Update(Ap.Connected(Ap.RuckusA), true);
        saves = 0;

        module.BeginRenameCommand.Execute(null);
        Assert.True(module.IsEditing);
        Assert.Equal("Ruckus AP 01", module.AliasDraft);
        module.AliasDraft = "Main hall";
        module.SaveAliasCommand.Execute(null);

        Assert.False(module.IsEditing);
        Assert.Equal("Main hall", module.DisplayName);
        Assert.Equal("Ruckus AP 01", module.AutomaticName);
        Assert.True(module.HasAlias);
        Assert.Equal("00:11:22:00:00:01", module.Bssid);
        Assert.Equal(1, saves);

        module.ClearAliasCommand.Execute(null);
        Assert.Equal("Ruckus AP 01", module.DisplayName);
        Assert.Equal(2, saves);
    }

    [Fact]
    public void Cancelled_rename_changes_nothing()
    {
        var module = Module();
        module.Update(Ap.Connected(Ap.RuckusA), true);
        module.BeginRenameCommand.Execute(null);
        module.AliasDraft = "Typo";
        module.CancelRenameCommand.Execute(null);

        Assert.Equal("Ruckus AP 01", module.DisplayName);
        Assert.Null(_directory.Find(Ap.RuckusA)!.Alias);
    }

    [Fact]
    public void Adapter_change_restarts_the_count()
    {
        var module = Module();
        module.Update(Ap.Connected(Ap.RuckusA), true);
        module.Update(Ap.Connected(Ap.RuckusB), true);
        module.ResetTracking();
        module.Update(Ap.Connected(Ap.RuckusA), true);

        Assert.Equal(0, module.ApChanges);
        Assert.Null(module.Notification);
    }
}

/// <summary>Workspace sections in the real settings file, through the main view model.</summary>
[Collection(ViewModelCollection.Name)]
public sealed class WorkspacePersistenceTests
{
    [Fact]
    public async Task Layout_is_saved_without_restarting_monitoring()
    {
        await using var h = new Harness();
        await h.ViewModel.StartCommand.ExecuteAsync();

        h.ViewModel.AccessPoint.MoveTo(DockZone.Right);

        Assert.True(h.ViewModel.IsRunning);
        var file = h.Files.Files[Harness.SettingsPath];
        Assert.Contains("\"workspace\"", file, StringComparison.Ordinal);
        Assert.Contains("\"right\"", file, StringComparison.Ordinal);
        Assert.Contains("\"intervals\"", file, StringComparison.Ordinal);
        Assert.Empty(h.ViewModel.Notices);
    }

    [Fact]
    public async Task Saved_layout_and_aliases_are_restored()
    {
        var json = """
            {
              "schemaVersion": 1,
              "workspace": { "version": 1, "leftFraction": 0.4, "topFraction": 0.6,
                             "modules": [ { "id": "accessPoint", "zone": "bottom", "style": "gauge", "sound": false } ] },
              "accessPoints": { "version": 1, "counters": { "Unknown": 1 }, "known": [
                { "bssid": "10:20:30:40:50:60", "vendor": "Unknown", "number": 1, "alias": "Foyer",
                  "firstSeen": "2026-11-26T14:00:00+00:00", "lastSeen": "2026-11-26T14:00:00+00:00" } ] }
            }
            """;
        await using var h = new Harness(json);

        Assert.Equal(DockZone.Bottom, h.ViewModel.Workspace.Layout.AccessPointZone);
        Assert.True(h.ViewModel.AccessPoint.IsGauge);
        Assert.Equal(0.4, h.ViewModel.Workspace.Layout.Topology.RectOf(DockZone.Left)!.Value.Width, 4); // version 1 migrated
        Assert.Equal("Foyer", h.ViewModel.AccessPoint.NameOf("10:20:30:40:50:60"));
        Assert.Empty(h.ViewModel.Notices);
    }

    [Fact]
    public async Task Changing_monitoring_settings_keeps_the_workspace()
    {
        await using var h = new Harness();
        h.ViewModel.AccessPoint.UseGaugeCommand.Execute(null);

        var editor = h.ViewModel.CreateSettingsEditor();
        editor.IcmpIntervalMs = 500;
        Assert.True(await h.ViewModel.ApplyEditedSettingsAsync(editor));

        var file = h.Files.Files[Harness.SettingsPath];
        Assert.Contains("\"gauge\"", file, StringComparison.Ordinal);
        Assert.Contains("\"icmpMs\": 500", file, StringComparison.Ordinal);
    }
}
