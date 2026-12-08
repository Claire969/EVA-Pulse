using System.Globalization;
using System.Text.RegularExpressions;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Tests.Support;

namespace EvaPulse.Presentation.Tests;

/// <summary>Phase 6.2 UI refinement: edit model of the four-octet IPv4 control (pure, no WPF).</summary>
public sealed class Ipv4OctetsTests
{
    [Theory]
    [InlineData("192.168.1.20", "192", "168", "1", "20")]
    [InlineData("192.168..5", "192", "168", "", "5")]
    [InlineData("", "", "", "", "")]
    [InlineData("10.0", "10", "0", "", "")]
    public void Split_always_gives_four_octets(string text, string a, string b, string c, string d)
    {
        Assert.Equal(new[] { a, b, c, d }, Ipv4Octets.Split(text));
    }

    [Fact]
    public void Join_keeps_partial_input_and_all_empty_is_a_blank_field()
    {
        Assert.Equal("192.168..5", Ipv4Octets.Join(new[] { "192", "168", "", "5" }));
        Assert.Equal(string.Empty, Ipv4Octets.Join(new[] { "", "", "", "" }));
        Assert.Equal("10.0.0.1", Ipv4Octets.Join(Ipv4Octets.Split("10.0.0.1")));
    }

    [Theory]
    [InlineData("0", true)]
    [InlineData("255", true)]
    [InlineData("256", false)]
    [InlineData("257", false)]
    [InlineData("1000", false)]
    [InlineData("a1", false)]
    [InlineData("", false)]
    public void Octets_are_never_clamped(string octet, bool valid)
    {
        Assert.Equal(valid, Ipv4Octets.IsValidOctet(octet));
        Assert.Equal(!valid && octet.Length > 0, Ipv4Octets.IsInvalidOctet(octet));
    }

    [Fact]
    public void Pasting_a_whole_address_keeps_it_unchanged_even_when_invalid()
    {
        Assert.Equal("192.168.1.20", Ipv4Octets.NormalizePaste("  192.168.1.20 ", allowPrefix: false));
        Assert.Equal("192.168.1.300", Ipv4Octets.NormalizePaste("192.168.1.300", allowPrefix: false)); // no silent fix
        Assert.Equal("/24", Ipv4Octets.NormalizePaste("/24", allowPrefix: false)); // not a mask field
    }

    [Theory]
    [InlineData("/24", "255.255.255.0")]
    [InlineData("/ 16", "255.255.0.0")]
    [InlineData("/30", "255.255.255.252")]
    [InlineData("255.255.255.0", "255.255.255.0")]
    [InlineData("/33", "/33")] // invalid prefix: kept as typed and reported
    public void Mask_field_turns_a_pasted_prefix_into_a_dotted_mask(string pasted, string expected)
    {
        Assert.Equal(expected, Ipv4Octets.NormalizePaste(pasted, allowPrefix: true));
    }

    [Fact]
    public void Blank_optional_fields_are_valid_and_required_fields_are_not()
    {
        Assert.Null(Ipv4Octets.FieldProblem(DraftField.Gateway, string.Empty));
        Assert.Null(Ipv4Octets.FieldProblem(DraftField.Dns1, "..."));
        Assert.Null(Ipv4Octets.FieldProblem(DraftField.Dns2, null));
        Assert.Equal("Required.", Ipv4Octets.FieldProblem(DraftField.Address, string.Empty));
        Assert.Equal("Required.", Ipv4Octets.FieldProblem(DraftField.Mask, string.Empty));
    }

    [Fact]
    public void Field_problems_name_the_cause()
    {
        Assert.Contains("0 to 255", Ipv4Octets.FieldProblem(DraftField.Address, "192.168.1.256"), StringComparison.Ordinal);
        Assert.Contains("Incomplete", Ipv4Octets.FieldProblem(DraftField.Gateway, "192.168.1."), StringComparison.Ordinal);
        Assert.Contains("contiguous", Ipv4Octets.FieldProblem(DraftField.Mask, "255.0.255.0"), StringComparison.Ordinal);
        Assert.Null(Ipv4Octets.FieldProblem(DraftField.Mask, "255.255.255.0"));
        Assert.Null(Ipv4Octets.FieldProblem(DraftField.Address, "10.0.0.1"));
        Assert.True(Ipv4Octets.IsComplete("1.2.3.4"));
        Assert.False(Ipv4Octets.IsComplete("1.2.3."));
    }
}

/// <summary>Phase 6.2 UI refinement: validation timing, per-row restore, latency and lease history in the view model.</summary>
public sealed class IpUiRefinementTests
{
    private const string Eth = Adapters.EthernetId;
    private const string Wifi = Adapters.WifiId;

    [Fact]
    public async Task No_error_flood_on_an_empty_draft_or_after_reset()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Down(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.Link == LinkState.Down);

        AssertNoShownErrors(vm);
        Assert.False(vm.DraftValid);
        Assert.False(vm.ApplyCommand.CanExecute(null));

        vm.ResetCommand.Execute(null);
        AssertNoShownErrors(vm);
    }

    [Fact]
    public async Task Errors_appear_when_a_field_is_left_or_complete_and_apply_follows_validity()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.CanWrite && vm.AddressText.Length > 0);
        Assert.True(vm.ApplyCommand.CanExecute(null));

        vm.AddressText = "192.168.77.";
        Assert.Null(vm.AddressError); // still typing: no error yet
        Assert.False(vm.ApplyCommand.CanExecute(null)); // but Apply is already disabled

        vm.Touch(DraftField.Address); // left the field
        Assert.Contains("Incomplete", vm.AddressError, StringComparison.Ordinal);

        vm.GatewayText = "192.168.77.300"; // complete: judged at once
        Assert.Contains("0 to 255", vm.GatewayError, StringComparison.Ordinal);

        vm.AddressText = "192.168.77.80";
        vm.GatewayText = "192.168.77.1";
        Assert.Null(vm.AddressError);
        Assert.Null(vm.GatewayError);
        Assert.True(vm.ApplyCommand.CanExecute(null));
        Assert.Empty(world.Writer.Requests); // editing and leaving fields never writes
    }

    [Fact]
    public async Task Blank_gateway_and_dns_are_accepted_by_the_draft()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.CanWrite && vm.AddressText.Length > 0);

        vm.GatewayText = string.Empty;
        vm.Dns1Text = string.Empty;
        vm.Dns2Text = string.Empty;

        Assert.Null(vm.GatewayError);
        Assert.Null(vm.Dns1Error);
        Assert.True(vm.DraftValid);
        Assert.NotNull(vm.DraftTarget());
    }

    [Fact]
    public async Task Restore_puts_back_one_field_from_the_last_dhcp_data_without_writing()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => world.Book.CachedLease(Eth) is not null && vm.AddressText.Length > 0);

        vm.AddressText = "192.168.77.99";
        vm.GatewayText = "192.168.77.254";
        Assert.True(vm.RestoreGatewayCommand.CanExecute(null));

        vm.RestoreGatewayCommand.Execute(null);

        Assert.Equal("192.168.77.1", vm.GatewayText);
        Assert.Equal("192.168.77.99", vm.AddressText); // other fields untouched
        Assert.True(vm.IsDirty);
        Assert.Empty(world.Writer.Requests);

        var focus = 0;
        vm.FocusLastOctetRequested += (_, _) => focus++;
        vm.RestoreAddressCommand.Execute(null);
        Assert.Equal("192.168.77.37", vm.AddressText);
        Assert.Equal(1, focus);
    }

    [Fact]
    public async Task Restore_is_disabled_without_dhcp_data_for_this_adapter()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        world.Reader.Set(Wifi, Snap4.Down(Wifi));
        var eth = world.Create(Eth);
        await world.Pump(eth, () => world.Book.CachedLease(Eth) is not null);

        var wifi = world.Create(Wifi);
        await world.Pump(wifi, () => wifi.Link == LinkState.Down);

        Assert.False(wifi.RestoreAddressCommand.CanExecute(null));
        Assert.False(wifi.RestoreMaskCommand.CanExecute(null));
        Assert.False(wifi.RestoreGatewayCommand.CanExecute(null));
        Assert.False(wifi.RestoreDns1Command.CanExecute(null));
        Assert.False(wifi.RestoreDns2Command.CanExecute(null));
        wifi.RestoreAddressCommand.Execute(null); // guarded: does nothing
        Assert.Equal(string.Empty, wifi.AddressText);
    }

    [Fact]
    public async Task Latency_is_unavailable_without_a_notification_then_measured_once_per_event()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.AddressState == AddressState.Dhcp);

        Assert.StartsWith("Not measured yet", vm.LatencyText, StringComparison.Ordinal);

        world.Reader.Set(Eth, Snap4.Dhcp(Eth, "192.168.77.38"));
        vm.NotifyChanged();
        await world.Pump(vm, () => vm.ActualText.Contains(".38", StringComparison.Ordinal));
        var measured = vm.LatencyText;

        var ms = int.Parse(Regex.Match(measured!, @"display (\d+) ms").Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.InRange(ms, 0, 2000); // a few coalesce/tick steps, never an absolute clock value

        await world.Pump(vm, maxTicks: 30); // ordinary polls: no notification, nothing re-measured
        Assert.Equal(measured, vm.LatencyText);
    }

    [Fact]
    public async Task After_a_static_address_the_old_dhcp_lease_is_labelled_as_history()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.AddressState == AddressState.Dhcp);
        Assert.Null(vm.LastDhcpText);

        world.Reader.Set(Eth, Snap4.Dhcp(Eth, "192.168.77.60") with { AddressMode = Ipv4Mode.Static, DhcpServer = null });
        vm.NotifyChanged();
        await world.Pump(vm, () => vm.AddressState == AddressState.Static);

        Assert.Contains("192.168.77.37", vm.LastDhcpText, StringComparison.Ordinal);
        Assert.Contains("history, not the current configuration", vm.LastDhcpText, StringComparison.Ordinal);
        Assert.Contains("static", vm.LeaseText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("192.168.77.60", vm.LeaseText, StringComparison.Ordinal);
        Assert.DoesNotContain("192.168.77.37", vm.LeaseText, StringComparison.Ordinal);
    }

    [Fact]
    public void A_notification_burst_is_measured_from_its_first_event_and_consumed_once()
    {
        var s = new RefreshScheduler();
        Assert.Null(s.ConsumeNotification());

        s.Notify(TimeSpan.FromMilliseconds(1000));
        s.Notify(TimeSpan.FromMilliseconds(1040));

        Assert.Equal(TimeSpan.FromMilliseconds(1000), s.ConsumeNotification());
        Assert.Null(s.ConsumeNotification()); // the next poll is not a notification

        s.Notify(TimeSpan.FromMilliseconds(5000));
        s.Rebind(TimeSpan.FromMilliseconds(5010)); // adapter switched: the pending measurement is dropped
        Assert.Null(s.ConsumeNotification());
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
