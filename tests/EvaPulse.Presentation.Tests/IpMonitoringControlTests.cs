using EvaPulse.Core.Ipv4;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Tests.Support;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// Phase 6.2.2-a5: the per-instance monitoring control next to the adapter selector — run state (Stopped / Waiting /
/// Running / Error), independence between instances, and the explicit interface-binding limitation.
/// </summary>
public sealed class IpMonitoringControlTests
{
    private const string Eth = Adapters.EthernetId; // not the default-route interface in the fakes
    private const string Wifi = Adapters.WifiId; // carries the default route in the fakes

    [Fact]
    public async Task A_new_instance_is_stopped_and_play_runs_only_this_instance()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        world.Reader.Set(Wifi, Snap4.Dhcp(Wifi, "172.16.0.9", "172.16.0.1"));
        var eth = world.Create(Eth);
        var wifi = world.Create(Wifi);
        await world.Pump(eth, () => eth.Link == LinkState.Up);
        await world.Pump(wifi, () => wifi.Link == LinkState.Up);

        Assert.Equal(MonitoringRunState.Stopped, eth.MonitorState);
        Assert.Equal("Stopped", eth.MonitorStateText);

        eth.PlayStopCommand.Execute(null);
        Assert.Equal(MonitoringRunState.Waiting, eth.MonitorState); // started, no answer yet
        await world.Pump(eth, () => eth.MonitorState == MonitoringRunState.Running);

        Assert.Equal(MonitoringRunState.Running, eth.MonitorState);
        Assert.Equal("Running", eth.MonitorStateText);
        Assert.Equal(MonitoringRunState.Stopped, wifi.MonitorState);

        eth.PlayStopCommand.Execute(null);
        Assert.Equal(MonitoringRunState.Stopped, eth.MonitorState);
    }

    [Fact]
    public async Task Unanswered_requests_keep_monitoring_running_monitoring_state_is_not_link_health()
    {
        var world = new IpWorld { PingReplies = false };
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var eth = world.Create(Eth);
        await world.Pump(eth, () => eth.Link == LinkState.Up);

        eth.PlayStopCommand.Execute(null);
        await world.Pump(eth, () => eth.Dot == PingDot.Unreachable, maxTicks: 120);

        Assert.Equal(PingDot.Unreachable, eth.Dot);
        Assert.Equal(MonitoringRunState.Running, eth.MonitorState);
    }

    [Fact]
    public async Task No_link_or_address_is_waiting()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Down(Eth));
        var eth = world.Create(Eth);
        await world.Pump(eth, () => eth.Link == LinkState.Down);

        eth.PlayStopCommand.Execute(null);
        await world.Pump(eth, maxTicks: 30);

        Assert.Equal(MonitoringRunState.Waiting, eth.MonitorState);
        Assert.Contains("waiting for a usable IPv4", eth.MonitorStateToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_invalid_target_is_a_monitoring_error_until_corrected()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var eth = world.Create(Eth);
        await world.Pump(eth, () => eth.Link == LinkState.Up);

        eth.PingTarget = "not-an-address";
        eth.PlayStopCommand.Execute(null);
        await world.Pump(eth, () => eth.MonitorState == MonitoringRunState.Error);

        Assert.Equal(MonitoringRunState.Error, eth.MonitorState);
        Assert.Equal("Error", eth.MonitorStateText);
        Assert.Contains("not a valid IPv4", eth.MonitorStateToolTip, StringComparison.Ordinal);

        eth.PingTarget = "1.1.1.1";
        await world.Pump(eth, () => eth.MonitorState == MonitoringRunState.Running);
        Assert.Equal(MonitoringRunState.Running, eth.MonitorState);
    }

    [Fact]
    public async Task An_icmp_failure_is_an_error_not_a_lost_packet_and_stop_clears_it()
    {
        var world = new IpWorld { PingThrows = true };
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var eth = world.Create(Eth);
        await world.Pump(eth, () => eth.Link == LinkState.Up);

        eth.PlayStopCommand.Execute(null);
        await world.Pump(eth, () => eth.MonitorState == MonitoringRunState.Error);

        Assert.Equal(MonitoringRunState.Error, eth.MonitorState);
        Assert.Contains("ICMP error", eth.MonitorStateToolTip, StringComparison.Ordinal);
        Assert.Equal(PingDot.Collecting, eth.Dot); // no loss recorded for a failure of our own

        world.PingThrows = false;
        await world.Pump(eth, () => eth.MonitorState == MonitoringRunState.Running);
        Assert.Equal(MonitoringRunState.Running, eth.MonitorState);

        eth.PlayStopCommand.Execute(null);
        Assert.Equal(MonitoringRunState.Stopped, eth.MonitorState);
    }

    [Fact]
    public async Task Results_are_interface_specific_only_on_the_default_route_interface()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        world.Reader.Set(Wifi, Snap4.Dhcp(Wifi, "172.16.0.9", "172.16.0.1"));
        var eth = world.Create(Eth);
        var wifi = world.Create(Wifi);
        await world.Pump(eth, () => eth.Link == LinkState.Up);
        await world.Pump(wifi, () => wifi.Link == LinkState.Up);

        Assert.True(wifi.IsInterfaceSpecific);
        Assert.Contains("Results are for this interface", wifi.MeasurementScope, StringComparison.Ordinal);

        Assert.False(eth.IsInterfaceSpecific);
        Assert.Contains("route is not verified", eth.MeasurementScope, StringComparison.Ordinal);
        Assert.Contains("route is not verified", eth.MonitorStateToolTip, StringComparison.Ordinal);
    }
}
