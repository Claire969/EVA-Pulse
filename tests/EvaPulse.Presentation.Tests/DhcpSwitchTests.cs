using System.Net;
using EvaPulse.Core.Ipv4;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Tests.Support;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// r5.4.3 — IP Navigator DHCP switch: DHCP → fixed opens the review of a fixed IP keeping exactly what DHCP gave;
/// fixed → DHCP opens the review of "Return to DHCP"; nothing is written without the usual confirmation.
/// </summary>
public sealed class DhcpSwitchTests
{
    private const string Eth = Adapters.EthernetId;

    [Fact]
    public async Task Dhcp_on_opens_the_overlay_on_a_fixed_ip_that_keeps_what_dhcp_gave()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.CanWrite);
        Assert.True(vm.IsDhcp);
        Assert.True(vm.ToggleDhcpCommand.CanExecute(null));

        vm.ToggleDhcpCommand.Execute(null);

        // r5.4.4 (authorized change): the concise Configuration Overlay replaces the review dialog
        var overlay = vm.Overlay;
        Assert.NotNull(overlay);
        Assert.Equal(ConfigurationOverlayKind.Freeze, overlay.Kind);
        Assert.True(vm.IsDhcpPending);
        Assert.True(vm.IsDhcp); // the switch still shows the actual mode
        var target = overlay.Target;
        Assert.Equal(Ipv4Mode.Static, target.AddressMode);
        Assert.Equal(IPAddress.Parse("192.168.77.37"), target.Address);
        Assert.Equal(24, target.PrefixLength);
        Assert.Equal(IPAddress.Parse("192.168.77.1"), target.Gateway);
        Assert.Equal(Ipv4Mode.Static, target.DnsMode);
        Assert.Equal(new[] { IPAddress.Parse("192.168.77.1"), IPAddress.Parse("1.1.1.1") }, target.DnsServers);
        overlay.CancelCommand.Execute(null);
        Assert.Null(vm.Overlay);
        Assert.False(vm.IsDhcpPending);
        Assert.Empty(world.Writer.Requests); // nothing written without an explicit apply
    }

    [Fact]
    public async Task Fixed_ip_opens_the_return_to_dhcp_overlay()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth) with { AddressMode = Ipv4Mode.Static, DnsMode = Ipv4Mode.Static, DhcpServer = null });
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.CanWrite);
        Assert.False(vm.IsDhcp);
        Assert.True(vm.IsDhcpKnown);

        vm.ToggleDhcpCommand.Execute(null);

        Assert.NotNull(vm.Overlay);
        Assert.Equal(ConfigurationOverlayKind.ReturnToDhcp, vm.Overlay.Kind);
        Assert.Equal(Ipv4Mode.Automatic, vm.Overlay.Target.AddressMode);
        Assert.Equal(Ipv4Mode.Automatic, vm.Overlay.Target.DnsMode);
        Assert.Empty(world.Writer.Requests);
    }

    [Fact]
    public async Task A_self_assigned_address_is_never_frozen_the_editor_asks_for_one()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Apipa(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.CanWrite);

        Ipv4EditViewModel? editor = null;
        vm.EditorRequested += (_, e) => editor = e;
        vm.ToggleDhcpCommand.Execute(null);

        Assert.Null(vm.Overlay); // no usable lease: no overlay that would freeze it
        Assert.NotNull(editor);
        Assert.False(editor.IsReviewing); // stays on the draft: the address must be entered
        Assert.Null(editor.Target?.Address);
        Assert.Empty(world.Writer.Requests);
    }

    [Fact]
    public void The_switch_sits_in_the_ip_navigator_top_row_and_only_opens_the_review()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "release.json")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var view = File.ReadAllText(Path.Combine(dir.FullName, "src", "EvaPulse.App", "Views", "IpInstanceView.xaml"));
        Assert.Contains("<Button Grid.Column=\"3\" Margin=\"6,0,0,0\" VerticalAlignment=\"Center\" Command=\"{Binding ToggleDhcpCommand}\"", view, StringComparison.Ordinal);
        Assert.Contains("<DataTrigger Binding=\"{Binding IsDhcp}\" Value=\"True\">", view, StringComparison.Ordinal);
    }
}
