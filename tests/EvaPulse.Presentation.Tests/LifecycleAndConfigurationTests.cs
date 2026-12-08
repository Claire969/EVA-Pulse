using System.Text.Json.Nodes;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// Phase 6.2.2 addenda: lazy module lifecycle, Pulse Dock start-up policy (session vs layout restoration) and the
/// configuration snapshot (save / restore / reset). View-model level only: windows, dialogs and measurements are manual
/// (WINDOWS_VALIDATION.md §19).
/// </summary>
[Collection(ViewModelCollection.Name)]
public sealed class LifecycleAndConfigurationTests
{
    private static readonly Guid SavedInstance = Guid.Parse("6a1d5b0e-0000-4000-8000-000000000001");

    /// <summary>Settings with an open, floating, pinned IP instance and a floating Access Point, plus a desktop section.</summary>
    private static string SessionJson(bool restoreSession, bool restoreLayout = true, bool withDesktop = true) =>
        "{ \"schemaVersion\": 1,"
        + " \"workspace\": { \"version\": 1, \"leftFraction\": 0.4, \"topFraction\": 0.6, \"modules\": ["
        + "   { \"id\": \"accessPoint\", \"zone\": \"bottom\", \"style\": \"gauge\", \"visible\": true, \"floating\": true, \"pinned\": true,"
        + "     \"bounds\": { \"left\": 100, \"top\": 100, \"width\": 340, \"height\": 260 } },"
        + "   { \"id\": \"ipConfiguration\", \"instance\": \"" + SavedInstance.ToString("D") + "\", \"adapterId\": \"" + Adapters.EthernetId.Replace("\"", string.Empty, StringComparison.Ordinal) + "\","
        + "     \"zone\": \"left\", \"floating\": true, \"pinned\": true, \"pingTarget\": \"9.9.9.9\","
        + "     \"bounds\": { \"left\": 300, \"top\": 200, \"width\": 340, \"height\": 400 } } ] }"
        + (withDesktop
            ? ", \"desktop\": { \"version\": 1, \"launcherVisible\": true, \"workspaceVisible\": true, \"startWithWorkspace\": false,"
              + " \"restoreSession\": " + (restoreSession ? "true" : "false") + ", \"restoreLayout\": " + (restoreLayout ? "true" : "false") + " }"
            : string.Empty)
        + " }";

    // ----- Lazy lifecycle -----------------------------------------------------------------------------------------

    [Fact]
    public async Task Fresh_start_is_pulse_dock_only_with_no_instrument_and_no_probe()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);

        Assert.Empty(h.ViewModel.IpInstances);
        Assert.Empty(h.ViewModel.OpenModules);
        Assert.False(h.ViewModel.Workspace.IsAccessPointOpen);
        Assert.False(h.ViewModel.IsWorkspaceVisible);
        Assert.True(h.ViewModel.IsLauncherVisible);
        Assert.False(h.ViewModel.IsRunning);
        Assert.Equal("Closed", Assert.Single(h.ViewModel.Launcher.Items).StateText); // Access Point, closed
        Assert.Equal(2, h.ViewModel.Launcher.Registry.Count); // described, not constructed
        Assert.False(h.Files.Files.ContainsKey(Harness.SettingsPath)); // nothing written by merely starting
    }

    [Fact]
    public async Task Opening_twice_creates_one_instance()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);

        var first = h.ViewModel.AddIpInstance(Adapters.WifiId, null);
        var second = h.ViewModel.AddIpInstance(Adapters.WifiId, null);
        h.ViewModel.OpenAccessPoint();
        h.ViewModel.OpenAccessPoint();

        Assert.Same(first, second);
        Assert.Equal(2, h.ViewModel.OpenModules.Count);
    }

    [Fact]
    public async Task Minimizing_keeps_the_instance_alive_and_closing_releases_it_for_a_clean_reopening()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var ip = h.OpenWorkspaceWithFirstInstance();
        ip.DetachCommand.Execute(null);
        ip.MinimizeCommand.Execute(null);
        h.ViewModel.Tick();
        Assert.False(ip.IsDisposed);

        ip.AddressText = "10.0.0.20";
        h.ConfirmAnswer = true; // discard the edited draft
        ip.CloseCommand.Execute(null);
        Assert.True(ip.IsDisposed);
        Assert.DoesNotContain(ip, h.ViewModel.IpInstances);
        Assert.DoesNotContain(h.ViewModel.Launcher.Items, i => ReferenceEquals(i.Module, ip)); // not retained by Pulse Dock

        var reopened = h.ViewModel.AddIpInstance(Adapters.WifiId, null)!;
        Assert.NotSame(ip, reopened); // clean instance…
        Assert.Equal(ip.InstanceId, reopened.InstanceId); // …with the same identity and persisted configuration
        Assert.False(reopened.IsDisposed);
        Assert.False(reopened.IsDirty);
        Assert.Equal(string.Empty, reopened.AddressText); // the discarded draft does not come back
    }

    [Fact]
    public async Task Closing_instruments_never_stops_explicit_monitoring()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        await h.ViewModel.StartCommand.ExecuteAsync();
        var ip = h.OpenWorkspaceWithFirstInstance();

        h.ViewModel.CloseIpInstance(ip.InstanceId);
        h.ViewModel.AccessPoint.CloseCommand.Execute(null);

        Assert.True(h.ViewModel.IsRunning); // shared monitoring belongs to its own Start / Stop
    }

    // ----- Start-up policy ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Restore_previous_session_reopens_what_was_open_with_its_placement()
    {
        await using var h = new Harness(SessionJson(restoreSession: true), adapters: [Adapters.Wifi, Adapters.Ethernet]);

        var ip = Assert.Single(h.ViewModel.IpInstances);
        Assert.Equal(SavedInstance, ip.InstanceId);
        Assert.True(ip.IsFloating);
        Assert.True(ip.IsPinned);
        Assert.True(h.ViewModel.Workspace.IsAccessPointOpen);
        Assert.True(h.ViewModel.AccessPoint.IsFloating);
        Assert.True(h.ViewModel.IsWorkspaceVisible);
    }

    [Fact]
    public async Task Without_session_restore_nothing_opens_but_the_saved_layout_is_kept_for_later()
    {
        await using var h = new Harness(SessionJson(restoreSession: false), adapters: [Adapters.Wifi, Adapters.Ethernet]);

        Assert.Empty(h.ViewModel.IpInstances);
        Assert.False(h.ViewModel.Workspace.IsAccessPointOpen);
        Assert.False(h.ViewModel.IsWorkspaceVisible); // "Start with Pulse Workspace" is off
        Assert.Equal(0.4, h.ViewModel.Workspace.Layout.Topology.RectOf(DockZone.Left)!.Value.Width, 4);
        Assert.Equal("Closed", h.ViewModel.Launcher.Find("closed:" + Adapters.EthernetId.ToUpperInvariant())!.StateText);

        var ip = h.ViewModel.AddIpInstance(Adapters.EthernetId, null)!;
        Assert.Equal(SavedInstance, ip.InstanceId);
        Assert.True(ip.IsPinned);
        Assert.Equal(new IpConfig.WindowBounds(300, 200, 340, 400), ip.Bounds);
        Assert.Equal("9.9.9.9", ip.PingTarget);
        Assert.True(h.ViewModel.AccessPoint.IsGauge); // module preference restored when it is opened
    }

    [Fact]
    public async Task Without_layout_restore_instruments_open_with_the_default_placement_but_keep_their_preferences()
    {
        await using var h = new Harness(SessionJson(restoreSession: false, restoreLayout: false), adapters: [Adapters.Wifi, Adapters.Ethernet]);

        Assert.Equal(DockTopology.Default, h.ViewModel.Workspace.Layout.Topology);
        Assert.Null(h.ViewModel.Workspace.Layout.AccessPointBounds);
        var closed = Assert.Single(h.ViewModel.Workspace.Layout.ClosedIpInstances);
        Assert.Null(closed.Bounds);
        Assert.False(closed.Pinned);
        Assert.Equal("9.9.9.9", closed.PingTarget);
        Assert.Equal(SignalStyle.Gauge, h.ViewModel.Workspace.Layout.AccessPointStyle);
    }

    [Fact]
    public async Task Settings_from_before_pulse_dock_keep_their_previous_behaviour()
    {
        await using var h = new Harness(SessionJson(restoreSession: false, withDesktop: false), adapters: [Adapters.Wifi, Adapters.Ethernet]);

        Assert.Single(h.ViewModel.IpInstances);
        Assert.True(h.ViewModel.Workspace.IsAccessPointOpen);
        Assert.True(h.ViewModel.IsWorkspaceVisible);
        Assert.True(h.ViewModel.RestoreSession);
        Assert.True(h.ViewModel.StartWithWorkspace);
    }

    // ----- Configuration snapshot ------------------------------------------------------------------------------------

    [Fact]
    public async Task Configuration_round_trips_and_reopens_the_session_only_when_asked()
    {
        string exported;
        await using (var source = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]))
        {
            var ip = source.OpenWorkspaceWithFirstInstance();
            ip.DetachCommand.Execute(null);
            ip.PinCommand.Execute(null);
            source.ViewModel.AccessPoint.UseGaugeCommand.Execute(null);
            var editor = source.ViewModel.CreateSettingsEditor();
            editor.IcmpIntervalMs = 500;
            Assert.True(await source.ViewModel.ApplyEditedSettingsAsync(editor));
            source.ViewModel.RestoreSession = true;
            exported = source.ViewModel.ExportConfiguration();
        }

        Assert.True(ConfigurationSnapshot.TryParse(exported, out var parsed, out _));
        Assert.Equal(2, parsed!.OpenInstruments);

        await using var target = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        target.ConfirmAnswers.Enqueue(true);  // preview: restore
        target.ConfirmAnswers.Enqueue(false); // do not reopen the saved session
        var message = await target.ViewModel.RestoreConfigurationAsync(exported);

        Assert.StartsWith("Configuration restored", message, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromMilliseconds(500), target.ViewModel.IcmpInterval);
        Assert.Equal(SignalStyle.Gauge, target.ViewModel.Workspace.Layout.AccessPointStyle);
        Assert.True(target.ViewModel.RestoreSession);
        Assert.Empty(target.ViewModel.IpInstances); // session not reopened…
        Assert.Single(target.ViewModel.Workspace.Layout.ClosedIpInstances); // …but its placement is kept

        target.ConfirmAnswers.Enqueue(true);
        target.ConfirmAnswers.Enqueue(true); // this time: reopen
        await target.ViewModel.RestoreConfigurationAsync(exported);
        var reopened = Assert.Single(target.ViewModel.IpInstances);
        Assert.True(reopened.IsFloating);
        Assert.True(reopened.IsPinned);
        Assert.False(target.ViewModel.IsRunning); // restoring never starts monitoring
    }

    [Theory]
    [InlineData("{ this is not json", "damaged")]
    [InlineData("[1, 2, 3]", "JSON object")]
    [InlineData("{ \"format\": \"SomethingElse\", \"formatVersion\": 1 }", "not an EVA Pulse")]
    [InlineData("{ \"format\": \"EvaPulse.Configuration\", \"formatVersion\": 99, \"monitoring\": {} }", "newer EVA Pulse")]
    [InlineData("{ \"format\": \"EvaPulse.Configuration\", \"formatVersion\": 1 }", "no monitoring settings")]
    [InlineData("", "empty")]
    public async Task Bad_configuration_files_are_refused_and_change_nothing(string text, string reason)
    {
        await using var h = new Harness(adapters: [Adapters.Wifi]);
        h.ViewModel.AccessPoint.UseGaugeCommand.Execute(null); // creates the settings file
        var before = h.Files.Files[Harness.SettingsPath];
        var files = h.Files.Files.Count;

        var message = await h.ViewModel.RestoreConfigurationAsync(text);

        Assert.Contains(reason, message, StringComparison.Ordinal);
        Assert.Contains("Nothing was changed", message, StringComparison.Ordinal);
        Assert.Empty(h.ConfirmMessages); // refused before any question
        Assert.Equal(before, h.Files.Files[Harness.SettingsPath]);
        Assert.Equal(files, h.Files.Files.Count); // no backup, no partial write
    }

    [Fact]
    public async Task Restore_asks_before_dropping_an_edited_draft()
    {
        string exported;
        await using (var source = new Harness(adapters: [Adapters.Wifi]))
        {
            exported = source.ViewModel.ExportConfiguration(); // nothing open in it
        }

        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var ip = h.OpenWorkspaceWithFirstInstance();
        ip.AddressText = "10.0.0.20";
        h.ConfirmAnswers.Enqueue(true);  // preview: restore
        h.ConfirmAnswers.Enqueue(false); // keep the edited draft

        var message = await h.ViewModel.RestoreConfigurationAsync(exported);

        Assert.Contains("edited drafts kept", message, StringComparison.Ordinal);
        Assert.Same(ip, Assert.Single(h.ViewModel.IpInstances));
        Assert.Equal("10.0.0.20", ip.AddressText);
    }

    [Fact]
    public async Task Reset_needs_confirmation_keeps_a_backup_and_never_touches_the_network()
    {
        var writer = new ScriptedIpv4Writer();
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet], ipv4Writer: writer);
        h.OpenWorkspaceWithFirstInstance();
        h.ViewModel.AccessPoint.UseGaugeCommand.Execute(null);

        h.ConfirmAnswer = false;
        Assert.Contains("cancelled", await h.ViewModel.ResetToDefaultsAsync(), StringComparison.Ordinal);
        Assert.Equal(SignalStyle.Gauge, h.ViewModel.Workspace.Layout.AccessPointStyle);

        h.ConfirmAnswer = true;
        var message = await h.ViewModel.ResetToDefaultsAsync();

        Assert.StartsWith("Defaults restored", message, StringComparison.Ordinal);
        Assert.Equal(SignalStyle.Bar, h.ViewModel.Workspace.Layout.AccessPointStyle);
        Assert.Empty(h.ViewModel.IpInstances);
        Assert.False(h.ViewModel.Workspace.IsAccessPointOpen);
        Assert.Contains(h.Files.Files.Keys, k => k.Contains(".before-reset-", StringComparison.Ordinal));
        Assert.Empty(writer.Requests);
        Assert.False(h.ViewModel.IsRunning);
    }

    [Fact]
    public void Snapshot_contains_no_history_or_profiles()
    {
        var json = ConfigurationSnapshot.Create(new Core.Configuration.MonitoringSettings(), WorkspaceLayout.Default, DesktopLayout.Default, DateTimeOffset.UnixEpoch);
        var root = JsonNode.Parse(json)!.AsObject();

        Assert.Equal(ConfigurationSnapshot.Format, (string?)root["format"]);
        Assert.Null(root["accessPoints"]);
        Assert.Null(root["ipProfiles"]);
        Assert.Null(root["log"]);
        Assert.NotNull(root["monitoring"]);
        Assert.NotNull(root["workspace"]);
        Assert.NotNull(root["desktop"]);
    }
}
