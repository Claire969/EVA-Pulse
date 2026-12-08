using System.Net;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;
using EvaPulse.Core.Pulse;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Tests.Support;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// Phase 6.4 — IP instances as Pulse Core consumers: sharing, independent stop, presentation independence, route
/// refusal, global pause and release. Deterministic: the fake clock drives both the instances and the core.
/// </summary>
public sealed class IpPulseTests
{
    private const string Eth = Adapters.EthernetId;

    private static async Task<(IpWorld World, IpInstanceViewModel Ip)> Running()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var ip = world.Create(Eth);
        await world.Pump(ip, () => ip.Link == LinkState.Up);
        ip.PlayStopCommand.Execute(null);
        await world.Pump(ip, () => ip.MonitorState == MonitoringRunState.Running);
        return (world, ip);
    }

    private static PulseSubscription SameMeasurement(IpWorld world) => new()
    {
        ConsumerId = "classic:internet",
        ConsumerName = "Classic monitoring — Internet",
        Purpose = "test",
        Probe = new PulseProbeDefinition
        {
            Protocol = ProbeProtocol.IcmpEcho,
            ContextKind = ProbeKind.Internet,
            AdapterId = Eth,
            SourceAddress = IPAddress.Parse("192.168.77.37"),
            Target = "1.1.1.1",
            Timeout = IpInstanceViewModel.PingTimeout,
            Transport = world.Icmp,
        },
        Interval = TimeSpan.FromSeconds(1),
    };

    [Fact]
    public async Task An_ip_instance_and_another_consumer_of_the_same_measurement_share_one_send_per_second()
    {
        var (world, ip) = await Running();
        Assert.Equal(MonitoringRunState.Running, ip.MonitorState);
        var classic = world.Pulse.Subscribe(SameMeasurement(world));
        var before = world.PingCalls;

        await world.Pump(ip, maxTicks: 50); // 5 s of fake time

        var stream = Assert.Single(world.Pulse.GetSnapshot().Streams);
        Assert.Equal(2, stream.Consumers.Count);
        Assert.InRange(world.PingCalls - before, 4, 6); // one request per second, not two

        // Stopping the instance never stops the other consumer.
        ip.PlayStopCommand.Execute(null);
        await world.Pump(ip, maxTicks: 1);
        var afterStop = world.PingCalls;
        await world.Pump(ip, maxTicks: 30);
        Assert.Equal(MonitoringRunState.Stopped, ip.MonitorState);
        Assert.InRange(world.PingCalls - afterStop, 2, 4);
        Assert.Equal("classic:internet", Assert.Single(Assert.Single(world.Pulse.GetSnapshot().Streams).Consumers).ConsumerId);

        await classic.ReleaseAsync(); // the last consumer: released
        Assert.Empty(world.Pulse.GetSnapshot().Streams);
    }

    [Fact]
    public async Task Hiding_minimising_docking_and_detaching_never_touch_the_subscription()
    {
        var (world, ip) = await Running();
        var streamId = Assert.Single(world.Pulse.GetSnapshot().Streams).StreamId;

        ip.IsFloating = true;
        ip.IsMinimized = true;
        ip.Hide();
        ip.Show();
        ip.IsFloating = false;
        var before = world.PingCalls;
        await world.Pump(ip, maxTicks: 30);

        Assert.Equal(streamId, Assert.Single(world.Pulse.GetSnapshot().Streams).StreamId); // same stream, same lease
        Assert.InRange(world.PingCalls - before, 2, 4);
        Assert.Equal(MonitoringRunState.Running, ip.MonitorState);
    }

    [Fact]
    public async Task A_route_through_another_interface_is_refused_not_mislabelled()
    {
        var world = new IpWorld { Route = RouteVerdict.Mismatch };
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var ip = world.Create(Eth);
        await world.Pump(ip, () => ip.Link == LinkState.Up);
        var before = world.PingCalls;

        ip.PlayStopCommand.Execute(null);
        await world.Pump(ip, () => ip.MonitorState == MonitoringRunState.Error);

        Assert.Equal(MonitoringRunState.Error, ip.MonitorState);
        Assert.Contains("route mismatch", ip.MonitorStateToolTip, StringComparison.Ordinal);
        Assert.Equal(before, world.PingCalls);     // nothing sent through another interface
        Assert.Equal(PingDot.Collecting, ip.Dot);  // and nothing counted as loss
        Assert.False(ip.IsInterfaceSpecific);

        world.Route = RouteVerdict.Matched;
        await world.Pump(ip, () => ip.MonitorState == MonitoringRunState.Running, maxTicks: 40);
        Assert.Equal(MonitoringRunState.Running, ip.MonitorState);
        Assert.True(ip.IsInterfaceSpecific);
        Assert.Contains("route check matches", ip.MeasurementScope, StringComparison.Ordinal);
        Assert.DoesNotContain("guaranteed", ip.MeasurementScope, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_global_pause_is_waiting_without_loss_and_resume_continues()
    {
        var (world, ip) = await Running();
        var lostBefore = ip.PingText;

        world.Pulse.PauseAll();
        await world.Pump(ip, maxTicks: 1);
        var before = world.PingCalls;
        await world.Pump(ip, maxTicks: 40);

        Assert.Equal(before, world.PingCalls);
        Assert.Equal(MonitoringRunState.Waiting, ip.MonitorState);
        Assert.Contains("Pulse Core is paused", ip.MonitorStateToolTip, StringComparison.Ordinal);
        Assert.Equal(lostBefore, ip.PingText); // no artificial loss while paused

        world.Pulse.ResumeAll();
        await world.Pump(ip, () => world.PingCalls > before && ip.MonitorState == MonitoringRunState.Running, maxTicks: 30);
        Assert.Equal(MonitoringRunState.Running, ip.MonitorState);
    }

    [Fact]
    public async Task Closing_an_instance_releases_its_lease()
    {
        var (world, ip) = await Running();
        Assert.Single(world.Pulse.GetSnapshot().Streams);

        ip.Dispose();

        Assert.Empty(world.Pulse.GetSnapshot().Streams);
        Assert.Equal(PulseSchedulerHealth.Idle, world.Pulse.GetSnapshot().Health);
    }
}
