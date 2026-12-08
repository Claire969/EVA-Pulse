using System.Net;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Tests.Support;

namespace EvaPulse.Presentation.Tests;

/// <summary>Phase 6.2 UI refinement follow-up: automatic draft initialisation and per-row / global draft actions.</summary>
public sealed class IpDraftInitTests
{
    private const string Eth = Adapters.EthernetId;
    private const string Wifi = Adapters.WifiId;

    /// <summary>A static-only case: 10.77.11.24/8, gateway 10.99.99.1, never any DHCP data on this adapter.</summary>
    private static Ipv4Snapshot Static(string adapterId, string address = "10.77.11.24", int prefix = 8, string? gateway = "10.99.99.1", params string[] dns) =>
        Snap4.Dhcp(adapterId) with
        {
            AddressMode = Ipv4Mode.Static,
            DnsMode = Ipv4Mode.Static,
            DhcpServer = null,
            Addresses = [new IpAddressInfo(IPAddress.Parse(address), prefix)],
            Gateways = gateway is null ? [] : [IPAddress.Parse(gateway)],
            DnsServers = dns.Length == 0 ? [IPAddress.Parse("10.0.0.53")] : dns.Select(IPAddress.Parse).ToList(),
            StaticDnsServers = dns.Length == 0 ? [IPAddress.Parse("10.0.0.53")] : dns.Select(IPAddress.Parse).ToList(),
        };

    private static DhcpCacheEntry OldLease(string adapterId, string address = "192.168.50.20") =>
        new(adapterId, new DhcpLease(IPAddress.Parse(address), 24, IPAddress.Parse("192.168.50.1"), [IPAddress.Parse("192.168.50.1")], null, null, null),
            DateTimeOffset.UtcNow.AddDays(-2));

    [Fact]
    public async Task Static_interface_without_dhcp_history_fills_the_draft_from_the_current_configuration()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Static(Eth));
        var vm = world.Create(Eth);

        await world.Pump(vm, () => vm.AddressText.Length > 0);

        Assert.Equal("10.77.11.24", vm.AddressText);
        Assert.Equal("255.0.0.0", vm.MaskText);
        Assert.Equal("10.99.99.1", vm.GatewayText);
        Assert.Equal("10.0.0.53", vm.Dns1Text);
        Assert.Equal(string.Empty, vm.Dns2Text);
        Assert.Contains("current static configuration", vm.DraftNote, StringComparison.Ordinal);
        Assert.True(vm.FollowsCurrent);
        Assert.False(vm.IsDirty);
        Assert.Null(world.Book.CachedLease(Eth)); // a static configuration is never stored as DHCP data
        Assert.Null(vm.AddressError);
        Assert.Null(vm.MaskError);
        Assert.Empty(vm.DraftErrors);
    }

    [Fact]
    public async Task Dhcp_interface_fills_the_draft_from_the_current_lease_not_from_an_older_cached_one()
    {
        var world = new IpWorld();
        world.Book.SetCachedLease(OldLease(Eth));
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);

        await world.Pump(vm, () => vm.AddressText == "192.168.77.37");

        Assert.Equal("192.168.77.1", vm.GatewayText);
        Assert.Contains("current DHCP lease", vm.DraftNote, StringComparison.Ordinal);
        Assert.Equal("192.168.77.37", world.Book.CachedLease(Eth)!.Lease.Address.ToString()); // cache refreshed
    }

    [Fact]
    public async Task Without_a_usable_address_the_last_dhcp_lease_is_offered_as_history_then_replaced_by_the_current_one()
    {
        var world = new IpWorld();
        world.Book.SetCachedLease(OldLease(Eth));
        world.Reader.Set(Eth, Snap4.Down(Eth));
        var vm = world.Create(Eth);

        await world.Pump(vm, () => vm.Link == LinkState.Down);

        Assert.Equal("192.168.50.20", vm.AddressText);
        Assert.Contains("history, not active now", vm.DraftNote, StringComparison.Ordinal);
        Assert.Equal(Format.None, vm.ActualText); // the cached address is never shown as active

        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        vm.NotifyChanged();
        await world.Pump(vm, () => vm.AddressText == "192.168.77.37");
        Assert.Contains("current DHCP lease", vm.DraftNote, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("down")]
    [InlineData("waiting")]
    [InlineData("apipa")]
    public async Task No_usable_lease_and_no_history_leaves_an_honest_empty_draft_without_errors(string kind)
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, kind switch { "down" => Snap4.Down(Eth), "waiting" => Snap4.Waiting(Eth), _ => Snap4.Apipa(Eth) });
        var vm = world.Create(Eth);

        await world.Pump(vm, () => vm.DraftNote.StartsWith("Draft empty", StringComparison.Ordinal), maxTicks: 20);

        Assert.Equal(string.Empty, vm.AddressText);
        Assert.StartsWith("Draft empty", vm.DraftNote, StringComparison.Ordinal);
        Assert.Null(vm.AddressError);
        Assert.Null(vm.MaskError);
        Assert.Empty(vm.DraftErrors);
        Assert.False(vm.ApplyCommand.CanExecute(null));
        Assert.False(vm.LoadCurrentFieldCommand.CanExecute(DraftField.Address));
    }

    [Fact]
    public async Task Before_the_first_read_the_draft_waits_quietly_then_fills()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Static(Eth));
        world.Reader.Gate = new TaskCompletionSource();
        var vm = world.Create(Eth);

        vm.Tick(); // read starts and is held
        await Task.Delay(20);
        vm.Tick();

        Assert.Equal(string.Empty, vm.AddressText);
        Assert.StartsWith("Draft: reading the current configuration", vm.DraftNote, StringComparison.Ordinal);
        Assert.Null(vm.AddressError);
        Assert.Empty(vm.DraftErrors);
        Assert.False(vm.ApplyCommand.CanExecute(null));

        world.Reader.Gate.SetResult();
        world.Reader.Gate = null;
        await world.Pump(vm, () => vm.AddressText == "10.77.11.24");
        Assert.Equal("10.77.11.24", vm.AddressText);
    }

    [Fact]
    public async Task Edited_and_cleared_drafts_are_never_overwritten_by_new_reads()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Static(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.AddressText.Length > 0);

        vm.AddressText = "10.77.11.99";
        world.Reader.Set(Eth, Static(Eth, address: "10.77.11.25"));
        vm.NotifyChanged();
        await world.Pump(vm, () => vm.ActualText.Contains("10.77.11.25", StringComparison.Ordinal));
        Assert.Equal("10.77.11.99", vm.AddressText);
        Assert.True(vm.HasUnsavedDraft);

        vm.ResetCommand.Execute(null);
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        vm.NotifyChanged();
        await world.Pump(vm, () => vm.AddressState == AddressState.Dhcp);
        Assert.Equal(string.Empty, vm.AddressText); // Clear all stays clear
        AssertNoShownErrors(vm);

        vm.LoadCurrentCommand.Execute(null); // explicit: back to the current configuration, follows it again
        Assert.Equal("192.168.77.37", vm.AddressText);
        Assert.True(vm.FollowsCurrent);
        Assert.Empty(world.Writer.Requests);
    }

    [Fact]
    public async Task Explicit_load_dhcp_is_kept_while_the_interface_is_static()
    {
        var world = new IpWorld();
        world.Book.SetCachedLease(OldLease(Eth));
        world.Reader.Set(Eth, Static(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.AddressText == "10.77.11.24");

        vm.LoadDhcpCommand.Execute(null);
        Assert.Equal("192.168.50.20", vm.AddressText);
        Assert.Contains("history, not active now", vm.DraftNote, StringComparison.Ordinal);

        vm.NotifyChanged();
        await world.Pump(vm, maxTicks: 15);
        Assert.Equal("192.168.50.20", vm.AddressText); // not replaced by the static configuration
        Assert.False(vm.FollowsCurrent);
    }

    [Fact]
    public async Task Row_load_and_clear_change_only_their_row_and_never_write()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Static(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.AddressText.Length > 0);

        vm.AddressText = "10.77.11.99";
        vm.GatewayText = "10.0.0.1";
        vm.LoadCurrentFieldCommand.Execute(DraftField.Gateway);
        Assert.Equal("10.99.99.1", vm.GatewayText);
        Assert.Equal("10.77.11.99", vm.AddressText);

        vm.WipeFieldCommand.Execute(DraftField.Dns1);
        Assert.Equal(string.Empty, vm.Dns1Text);
        Assert.Equal("255.0.0.0", vm.MaskText);
        Assert.Null(vm.Dns1Error); // optional
        Assert.False(vm.WipeFieldCommand.CanExecute(DraftField.Dns1)); // already empty

        vm.Touch(DraftField.Address);
        vm.WipeFieldCommand.Execute(DraftField.Address);
        Assert.Null(vm.AddressError); // no immediate "Required" after an intentional clear
        Assert.False(vm.ApplyCommand.CanExecute(null));
        vm.Touch(DraftField.Address); // left again while still empty
        Assert.Equal(Ipv4Octets.Required, vm.AddressError);

        vm.LoadCurrentFieldCommand.Execute(DraftField.Address);
        Assert.Equal("10.77.11.24", vm.AddressText);
        Assert.Empty(world.Writer.Requests);
    }

    [Fact]
    public async Task Row_load_is_disabled_when_windows_reports_no_such_value()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Static(Eth, gateway: null));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.AddressText.Length > 0);

        Assert.True(vm.LoadCurrentFieldCommand.CanExecute(DraftField.Address));
        Assert.False(vm.LoadCurrentFieldCommand.CanExecute(DraftField.Gateway)); // no gateway: nothing invented
        Assert.False(vm.LoadCurrentFieldCommand.CanExecute(DraftField.Dns2));
        Assert.False(vm.RestoreFieldCommand.CanExecute(DraftField.Address)); // no DHCP history on this adapter
        Assert.False(vm.LoadCurrentFieldCommand.CanExecute("not a row"));
    }

    [Fact]
    public async Task Extra_dns_and_blank_optional_rows_are_preserved_in_the_target()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Static(Eth, dns: ["10.0.0.53", "10.0.0.54", "10.0.0.55"]));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.AddressText.Length > 0);

        Assert.Equal("10.0.0.54", vm.Dns2Text);
        vm.AddressText = "10.77.11.30";
        Assert.Equal(new[] { "10.0.0.53", "10.0.0.54", "10.0.0.55" }, vm.DraftTarget()!.DnsServers.Select(d => d.ToString()));

        vm.WipeFieldCommand.Execute(DraftField.Gateway);
        var target = vm.DraftTarget();
        Assert.NotNull(target);
        Assert.Null(target.Gateway);
        Assert.Equal(Ipv4Mode.Static, target.AddressMode);
        Assert.Equal(Ipv4Mode.Static, target.DnsMode);
    }

    [Fact]
    public async Task Switching_adapter_with_an_edited_draft_asks_and_never_carries_the_draft_over()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Static(Eth));
        world.Reader.Set(Wifi, Snap4.Dhcp(Wifi, "172.16.0.9", "172.16.0.1") with { AdapterName = "Wi-Fi" });
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.AddressText.Length > 0);
        vm.AddressText = "10.77.11.99";

        world.ConfirmAnswer = false;
        vm.SelectedAdapter = vm.Adapters.First(a => a.Info.Id == Wifi);
        Assert.Equal(Eth, vm.AdapterId);
        Assert.Equal("10.77.11.99", vm.AddressText);
        Assert.Single(world.Questions);

        world.ConfirmAnswer = true;
        vm.SelectedAdapter = vm.Adapters.First(a => a.Info.Id == Wifi);
        Assert.Equal(Wifi, vm.AdapterId);
        Assert.NotEqual("10.77.11.99", vm.AddressText);
        await world.Pump(vm, () => vm.AddressText == "172.16.0.9");
        Assert.Equal("172.16.0.9", vm.AddressText);
        Assert.False(vm.IsDirty);
    }

    [Fact]
    public async Task Detach_and_dock_keep_an_edited_draft()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.AddressText.Length > 0);
        vm.AddressText = "192.168.77.150";

        vm.DetachCommand.Execute(null);
        await world.Pump(vm, maxTicks: 5);
        vm.DockCommand.Execute(null);
        vm.NotifyChanged();
        await world.Pump(vm, maxTicks: 10);

        Assert.Equal("192.168.77.150", vm.AddressText);
        Assert.True(vm.IsDirty);
        Assert.Empty(world.Writer.Requests);
    }

    [Fact]
    public async Task Leaving_an_empty_row_without_editing_shows_no_required_message()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Down(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.Link == LinkState.Down);

        vm.Touch(DraftField.Address);
        vm.Touch(DraftField.Mask);
        AssertNoShownErrors(vm);

        vm.Dns1Text = "10.0.0.53"; // the user starts editing: required rows already left are now reported
        Assert.Equal(Ipv4Octets.Required, vm.AddressError);
        Assert.Equal(Ipv4Octets.Required, vm.MaskError);
    }

    [Fact]
    public void Draft_values_come_from_a_lease_and_missing_values_are_null()
    {
        var values = DraftValues.FromLease(new DhcpLease(IPAddress.Parse("10.1.2.3"), 16, null, [], null, null, null));

        Assert.Equal("255.255.0.0", values.Mask);
        Assert.Equal("10.1.2.3", values.Get(DraftField.Address));
        Assert.Null(values.Get(DraftField.Gateway));
        Assert.Null(values.Get(DraftField.Dns1));
        Assert.NotEqual(DraftValues.Blank, values);
    }

    private static void AssertNoShownErrors(IpInstanceViewModel vm)
    {
        Assert.Null(vm.AddressError);
        Assert.Null(vm.MaskError);
        Assert.Null(vm.GatewayError);
        Assert.Null(vm.Dns1Error);
        Assert.Null(vm.Dns2Error);
        Assert.Empty(vm.DraftErrors);
    }
}
