using System.Text.Json.Nodes;
using EvaPulse.Core.AccessPoints;
using EvaPulse.Core.Models;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// r5.2.1 — Simple inline editing goes through the existing draft and review only; the Access Point has its own Wi-Fi
/// source (Auto / explicit, never a silent fallback) that rebinds on hot-plug without a false roam or stale data; the
/// visible version comes from release.json.
/// </summary>
public sealed class ModulePolishTests
{
    private const string Eth = Adapters.EthernetId;

    private static readonly NetworkAdapterInfo WifiDown = Adapters.Wifi with { IsUp = false };

    private static readonly NetworkAdapterInfo Usb = new("{USB-WIFI}", "Wi-Fi 2", "USB wireless", AdapterKind.WiFi, true, "AA-BB-CC-00-00-09", 300_000_000, false);

    // ----- IP Simple inline editing -------------------------------------------------------------------------------

    [Fact]
    public async Task Opening_and_closing_a_field_never_applies_and_an_unchanged_draft_offers_no_apply()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.CanWrite);
        Ipv4EditViewModel? editor = null;
        vm.EditorRequested += (_, e) => editor = e;

        vm.BeginSimpleEditCommand.Execute(DraftField.Gateway);
        Assert.True(vm.IsEditingGateway);
        Assert.False(vm.SimpleDraftChanged);
        Assert.False(vm.ShowSimpleDraftActions);
        vm.EndSimpleEditCommand.Execute(null); // Enter / Escape / focus loss
        vm.PresentationMode = ModulePresentationMode.Advanced;
        vm.PresentationMode = ModulePresentationMode.Simple;

        Assert.Null(vm.SimpleEditing);
        Assert.Null(editor);
        Assert.Empty(world.Writer.Requests);
    }

    [Fact]
    public async Task A_simple_edit_is_the_shared_draft_and_apply_opens_the_existing_review()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.CanWrite);
        Ipv4EditViewModel? editor = null;
        vm.EditorRequested += (_, e) => editor = e;

        vm.BeginSimpleEditCommand.Execute(DraftField.Address);
        vm.AddressText = "192.168.77.80";
        vm.EndSimpleEditCommand.Execute(null);

        Assert.True(vm.SimpleDraftChanged);
        Assert.Equal("192.168.77.80", vm.SimpleAddressDraft);
        Assert.Null(vm.SimpleGatewayDraft);
        Assert.Contains("DHCP", vm.SimpleDraftNotice, StringComparison.Ordinal); // a DHCP interface would become static
        Assert.Equal("192.168.77.37", vm.SimpleAddress); // the actual address is still shown as actual

        vm.PresentationMode = ModulePresentationMode.Advanced; // the same draft is in the Advanced editor
        Assert.Equal("192.168.77.80", vm.AddressText);
        vm.PresentationMode = ModulePresentationMode.Simple;
        Assert.Empty(world.Writer.Requests);

        vm.ApplyCommand.Execute(null); // Simple's "Review & apply…" is the existing Apply → r5.4.4: the Configuration Overlay
        Assert.Null(editor); // no review dialog any more
        Assert.NotNull(vm.Overlay);
        Assert.Equal(Eth, vm.Overlay.AdapterId);
        Assert.Contains(vm.Overlay.Changes, c => c.Field == "IPv4 address" && c.After == "192.168.77.80");
        vm.Overlay.CancelCommand.Execute(null);
        Assert.Empty(world.Writer.Requests); // nothing written without confirmation
        Assert.Equal("192.168.77.80", vm.AddressText); // the draft is kept
    }

    [Fact]
    public async Task Discard_restores_the_draft_never_the_network_and_keeps_monitoring()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.CanWrite);
        vm.PlayStopCommand.Execute(null);
        await world.Pump(vm, () => world.PingCalls > 0);

        vm.BeginSimpleEditCommand.Execute(DraftField.Dns1);
        Assert.True(vm.IsEditingDns);
        vm.Dns1Text = "9.9.9.9";
        Assert.True(vm.ShowSimpleDraftActions);
        Assert.Equal("9.9.9.9", vm.SimpleDnsDraft?.Split(',')[0]);

        vm.DiscardSimpleDraftCommand.Execute(null);

        Assert.False(vm.SimpleDraftChanged);
        Assert.Equal(vm.CurrentValues(), new DraftValues(vm.AddressText, vm.MaskText, vm.GatewayText, vm.Dns1Text, vm.Dns2Text));
        Assert.True(vm.FollowsCurrent);
        Assert.Null(vm.SimpleEditing);
        Assert.Empty(world.Writer.Requests);
        Assert.True(vm.IsPinging); // monitoring untouched
        vm.Dispose();
    }

    [Fact]
    public async Task A_last_known_draft_is_labelled_as_such_and_discard_returns_to_it()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.IsSimpleCurrent);
        world.Reader.Set(Eth, Snap4.Down(Eth));
        vm.NotifyChanged();
        await world.Pump(vm, () => !vm.IsSimpleCurrent);
        var before = new DraftValues(vm.AddressText, vm.MaskText, vm.GatewayText, vm.Dns1Text, vm.Dns2Text);

        vm.BeginSimpleEditCommand.Execute(DraftField.Address);
        vm.AddressText = "192.168.77.81";
        Assert.True(vm.SimpleDraftChanged);
        Assert.Contains("not current", vm.SimpleDraftNotice, StringComparison.Ordinal);

        vm.DiscardSimpleDraftCommand.Execute(null);
        Assert.Equal(before, new DraftValues(vm.AddressText, vm.MaskText, vm.GatewayText, vm.Dns1Text, vm.Dns2Text));
        Assert.False(vm.SimpleDraftChanged);
        Assert.Empty(world.Writer.Requests);
        vm.Dispose();
    }

    // ----- Access Point Wi-Fi source ----------------------------------------------------------------------------

    [Fact]
    public void Auto_prefers_an_associated_wifi_adapter_and_never_a_wired_one()
    {
        Assert.Equal(Adapters.WifiId, AccessPointModuleViewModel.ResolveSource([Adapters.Ethernet, Adapters.Wifi], null, null)?.Id);
        Assert.Equal(Usb.Id, AccessPointModuleViewModel.ResolveSource([Adapters.Ethernet, WifiDown, Usb], null, null)?.Id);
        Assert.Equal(Adapters.WifiId, AccessPointModuleViewModel.ResolveSource([Adapters.Ethernet, WifiDown], null, null)?.Id); // present, no link
        Assert.Null(AccessPointModuleViewModel.ResolveSource([Adapters.Ethernet], null, null));
        Assert.Equal(Usb.Id, AccessPointModuleViewModel.ResolveSource([Adapters.Wifi, Usb], null, Usb.Id)?.Id); // stable while associated
    }

    [Fact]
    public void An_explicit_source_is_never_replaced_by_another_adapter()
    {
        Assert.Equal(Usb.Id, AccessPointModuleViewModel.ResolveSource([Adapters.Wifi, Usb], Usb.Id, null)?.Id);
        Assert.Null(AccessPointModuleViewModel.ResolveSource([Adapters.Wifi, Adapters.Ethernet], Usb.Id, Usb.Id)); // gone: none
        Assert.Equal(Usb.Id, AccessPointModuleViewModel.ResolveSource([Adapters.Wifi, Usb with { IsUp = false }], Usb.Id, null)?.Id);
    }

    [Fact]
    public void Hotplug_rebinds_without_a_false_roam_or_stale_values()
    {
        var ap = new AccessPointModuleViewModel(new AccessPointDirectory(Ap.Vendors()), WorkspaceLayout.Default, new ManualTime());
        var rebinds = 0;
        ap.SourceChanged += (_, _) => rebinds++;
        ap.ApplyAdapters([Adapters.Ethernet, Adapters.Wifi]);
        Assert.Equal(Adapters.WifiId, ap.SourceId);
        Assert.Equal(new[] { "Auto (associated Wi-Fi)", "Wi-Fi" }, ap.SourceChoices.Select(c => c.Label));
        ap.Update(Ap.Connected(Ap.RuckusA), true);
        Assert.True(ap.IsConnected);

        ap.ApplyAdapters([Adapters.Ethernet]); // Wi-Fi removed while running
        Assert.Null(ap.SourceId);
        Assert.False(ap.IsConnected); // nothing from the removed adapter shown as current
        Assert.Null(ap.RssiDbm);
        Assert.Equal("No Wi-Fi adapter is present.", ap.StatusText);

        ap.ApplyAdapters([Adapters.Ethernet, Adapters.Wifi]); // back
        Assert.Equal(Adapters.WifiId, ap.SourceId);
        ap.Update(Ap.Connected(Ap.RuckusB), true);
        Assert.Equal("0", ap.ApChangesText); // reappearing on another AP is not a roam
        Assert.Equal(3, rebinds);
    }

    [Fact]
    public void A_missing_explicit_source_is_shown_and_persisted_never_swapped()
    {
        var ap = new AccessPointModuleViewModel(new AccessPointDirectory(Ap.Vendors()), WorkspaceLayout.Default, new ManualTime());
        var saves = 0;
        ap.OptionsChanged += (_, _) => saves++;
        ap.ApplyAdapters([Adapters.Wifi, Usb]);
        ap.SourceAdapterId = Usb.Id;
        Assert.Equal(1, saves);
        Assert.Equal(Usb.Id, ap.SourceId);

        ap.ApplyAdapters([Adapters.Wifi]); // the USB adapter is unplugged
        Assert.Null(ap.SourceId); // not the built-in Wi-Fi
        Assert.Equal(Usb.Id, ap.SourceAdapterId);
        Assert.Contains(ap.SourceChoices, c => c.AdapterId == Usb.Id && c.Label.EndsWith("not present", StringComparison.Ordinal));
        Assert.Equal("Wi-Fi 2 — not present", ap.SourceText);
        Assert.Equal("The selected Wi-Fi adapter is not present.", ap.StatusText);

        ap.ApplyAdapters([Adapters.Wifi, Usb]);
        Assert.Equal(Usb.Id, ap.SourceId);
        Assert.Equal(1, saves); // hot-plug never rewrites the choice
    }

    [Fact]
    public void The_source_choice_is_saved_and_old_files_mean_auto()
    {
        var warnings = new List<string>();
        var layout = WorkspaceLayout.Default with { AccessPointAdapterId = Usb.Id };
        var read = WorkspaceLayout.FromJson(JsonNode.Parse(layout.ToJson().ToJsonString()), warnings);
        Assert.Equal(Usb.Id, read.AccessPointAdapterId);
        Assert.Empty(warnings);

        Assert.Null(WorkspaceLayout.FromJson(JsonNode.Parse("""{ "modules": [ { "id": "accessPoint" } ] }"""), warnings).AccessPointAdapterId);
        Assert.Empty(warnings);
        Assert.Null(WorkspaceLayout.FromJson(JsonNode.Parse("""{ "modules": [ { "id": "accessPoint", "wifiAdapterId": 3 } ] }"""), warnings).AccessPointAdapterId);
        Assert.Single(warnings);
    }

    [Fact]
    public async Task A_read_still_in_flight_for_a_previous_source_is_dropped()
    {
        var gate = new TaskCompletionSource();
        var channel = new WifiReadChannel(id =>
        {
            gate.Task.Wait();
            return Ap.Connected(Ap.RuckusA);
        });
        channel.Bind(Adapters.WifiId);
        channel.TryStart(TimeSpan.Zero, TimeSpan.FromSeconds(2));
        channel.TryStart(TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(2)); // never overlaps
        Assert.Equal(1, channel.Reads);

        channel.Bind(Usb.Id); // rebinding while the old read runs
        gate.SetResult();
        await WaitUntil(() => !channel.IsBusy);
        Assert.Null(channel.Take(TimeSpan.FromSeconds(1), DateTimeOffset.UtcNow)); // the old adapter's sample is not shown

        channel.TryStart(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        await WaitUntil(() => !channel.IsBusy);
        Assert.NotNull(channel.Take(TimeSpan.FromSeconds(1), DateTimeOffset.UtcNow));
        Assert.Equal(ReadCycleState.Waiting, channel.Cycle(TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(2)).State);
    }

    [Fact]
    public async Task The_access_point_reads_wifi_while_the_classic_adapter_is_wired()
    {
        var wifi = new ScriptedWifi { Answer = Ap.Connected(Ap.RuckusA) };
        var settings = $$"""{ "schemaVersion": 1, "adapter": { "id": "{{Adapters.EthernetId}}", "name": "Ethernet" } }""";
        await using var h = new Harness(settings, adapters: [Adapters.Ethernet, Adapters.Wifi], wifi: wifi);
        Assert.False(h.ViewModel.IsWifi); // Classic monitors the wired adapter

        Assert.True(await h.TickUntil(vm => vm.AccessPoint.IsConnected));
        Assert.Equal(Adapters.WifiId, h.ViewModel.AccessPoint.SourceId);
        Assert.Equal(0, h.PublicIp.Calls); // passive WLAN reads only
    }

    // ----- Version ----------------------------------------------------------------------------------------------

    [Fact]
    public void The_visible_version_comes_from_release_json()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "release.json")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var release = JsonNode.Parse(File.ReadAllText(Path.Combine(dir.FullName, "release.json")))!["version"]!.GetValue<string>();
        Assert.Equal("Version " + release, MainViewModel.VersionText(typeof(MainViewModel).Assembly));
        Assert.Equal(new Version(0, 1, 0, 0), typeof(MainViewModel).Assembly.GetName().Version); // product version unchanged
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }
}
