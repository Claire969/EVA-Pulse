using System.Collections.Concurrent;
using EvaPulse.Core.Configuration;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Statistics;
using EvaPulse.Core.Tests.Support;

namespace EvaPulse.Core.Tests.Monitoring;

/// <summary>
/// MonitoringEngine with simulated probes and real time (100 ms interval, 300 ms timeout).
/// Assertions use generous bounds so they hold on a loaded build machine.
/// </summary>
[Collection(TimingCollection.Name)]
public class MonitoringEngineTests
{
    private static StatisticsSnapshot Stats(MonitoringEngine engine, ProbeKind kind) =>
        engine.GetSnapshot().Probes[kind].Statistics!;

    // ----- Construction -----------------------------------------------------------------

    [Fact]
    public void Constructor_RequiresExactlyOneProbePerKind()
    {
        var network = new FakeNetwork(FakeNetwork.Connected());
        var set = new ProbeSet();

        Assert.Throws<ArgumentException>(() => new MonitoringEngine([set.Gateway, set.Internet], network));
        Assert.Throws<ArgumentException>(() =>
            new MonitoringEngine([set.Gateway, set.Internet, set.Dns, SimulatedProbe.Responding(ProbeKind.Dns)], network));
    }

    [Fact]
    public async Task InvalidSettings_AreRejected_AndNothingStarts()
    {
        var network = new FakeNetwork(FakeNetwork.Connected());
        await using var engine = new MonitoringEngine(new ProbeSet().All, network);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            engine.StartAsync(new MonitoringSettings { IcmpInterval = TimeSpan.FromMilliseconds(250) }));

        Assert.Equal(MonitoringState.Stopped, engine.State);
        Assert.Equal(0, network.SubscriberCount);
    }

    // ----- Independent probes and scheduling ----------------------------------------------

    [Fact]
    public async Task Start_RunsThreeIndependentProbes_AgainstResolvedTargets()
    {
        var set = new ProbeSet();
        await using var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected()));

        Assert.True(await engine.StartAsync(EngineTest.FastSettings));
        Assert.True(await EngineTest.Eventually(() => set.Gateway.Calls >= 3 && set.Internet.Calls >= 3 && set.Dns.Calls >= 1));

        var snapshot = engine.GetSnapshot();
        Assert.Equal(MonitoringState.Running, snapshot.State);
        Assert.All(snapshot.Probes.Values, p => Assert.Equal(ProbeRunStatus.Active, p.Status));
        Assert.Equal("192.168.1.1", snapshot.Probes[ProbeKind.Gateway].Statistics!.Context.Target);
        Assert.Equal("1.1.1.1", snapshot.Probes[ProbeKind.Internet].Statistics!.Context.Target);
        Assert.Equal("example.com", snapshot.Probes[ProbeKind.Dns].Statistics!.Context.DnsQueryName);
        Assert.All(set.Internet.Requests, r => Assert.Equal(TimeSpan.FromMilliseconds(300), r.Timeout));
    }

    [Fact]
    public async Task SilentTarget_DoesNotSlowDownTheOtherProbes()
    {
        var set = new ProbeSet(internet: SimulatedProbe.Silent(ProbeKind.Internet));
        await using var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected()));

        await engine.StartAsync(EngineTest.FastSettings);
        await Task.Delay(1500);
        await engine.StopAsync();

        // ~15 gateway requests expected in 1.5 s at 100 ms.
        Assert.InRange(Stats(engine, ProbeKind.Gateway).Sent, 11, 18);
        Assert.InRange(Stats(engine, ProbeKind.Internet).Sent, 11, 18);
        Assert.True(Stats(engine, ProbeKind.Internet).Session.Failed > 0);
        Assert.Null(Stats(engine, ProbeKind.Internet).Session.Latency);
    }

    [Fact]
    public async Task Schedule_DoesNotDrift_WhenTheProbeIsSlow()
    {
        // 90 ms per request at a 100 ms interval: a "send, wait, sleep" loop would manage
        // only ~10 requests in 2 s; a drift-free schedule sends ~20.
        var set = new ProbeSet(gateway: SimulatedProbe.Responding(ProbeKind.Gateway, latencyMs: 90));
        await using var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected()));

        await engine.StartAsync(EngineTest.FastSettings);
        await Task.Delay(2000);
        await engine.StopAsync();

        Assert.InRange(Stats(engine, ProbeKind.Gateway).Sent, 16, 23);
    }

    // ----- Timeouts ---------------------------------------------------------------------------

    [Fact]
    public async Task Timeouts_AreFailures_WithoutLatencyValues()
    {
        var set = new ProbeSet(internet: SimulatedProbe.Returning(ProbeKind.Internet, ProbeResponse.Timeout));
        await using var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected()));

        await engine.StartAsync(EngineTest.FastSettings);
        Assert.True(await EngineTest.Eventually(() => Stats(engine, ProbeKind.Internet).Session.Failed >= 3));

        var stats = Stats(engine, ProbeKind.Internet);
        Assert.Equal(0, stats.Session.Succeeded);
        Assert.Null(stats.Session.Latency);
        Assert.Null(stats.Latest!.RoundTripTime);
        Assert.Equal(ProbeOutcome.Timeout, stats.Latest.Outcome);
    }

    [Fact]
    public async Task ReplyAfterTheTimeout_CountsAsTimeout()
    {
        var late = ProbeResponse.Success(TimeSpan.FromMilliseconds(400)); // timeout is 300 ms
        var set = new ProbeSet(internet: SimulatedProbe.Returning(ProbeKind.Internet, late));
        await using var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected()));

        await engine.StartAsync(EngineTest.FastSettings);
        Assert.True(await EngineTest.Eventually(() => Stats(engine, ProbeKind.Internet).Session.Completed >= 3));

        var stats = Stats(engine, ProbeKind.Internet);
        Assert.Equal(0, stats.Session.Succeeded);
        Assert.Equal(stats.Session.Completed, stats.Session.Failed);
        Assert.Null(stats.Session.Latency);
    }

    [Fact]
    public async Task ProbeIgnoringItsTimeout_IsCutOffByTheHardDeadline()
    {
        var set = new ProbeSet(internet: SimulatedProbe.Hanging(ProbeKind.Internet));
        await using var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected()));

        await engine.StartAsync(EngineTest.FastSettings);
        Assert.True(await EngineTest.Eventually(() => Stats(engine, ProbeKind.Internet).Session.Failed >= 3));

        var probe = engine.GetSnapshot().Probes[ProbeKind.Internet];
        Assert.True(probe.AbandonedAttempts >= 3);

        // Each abandoned call was cancelled: concurrency stays within the engine limit.
        var limit = StatisticsOptions.For(
            TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(300), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(15)).MaxOutstandingRequests;
        Assert.InRange(set.Internet.MaxActive, 1, limit);
    }

    [Fact]
    public async Task MisbehavingProbe_NeverCompleting_CannotBlockStop()
    {
        var set = new ProbeSet(internet: SimulatedProbe.NeverCompleting(ProbeKind.Internet));
        await using var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected()));

        await engine.StartAsync(EngineTest.FastSettings);
        Assert.True(await EngineTest.Eventually(() => Stats(engine, ProbeKind.Internet).Session.Failed >= 1));

        var stop = engine.StopAsync();
        Assert.Same(stop, await Task.WhenAny(stop, Task.Delay(3000)));
        await stop;

        var stats = Stats(engine, ProbeKind.Internet);
        Assert.Equal(0, stats.Pending);
        Assert.Equal(0, stats.AwaitingOrdering);
    }

    // ----- Bounded concurrency ---------------------------------------------------------------

    [Fact]
    public async Task ConcurrentRequests_StayWithinTheLimit()
    {
        var settings = EngineTest.FastSettings with { ProbeTimeout = TimeSpan.FromMilliseconds(1000) };
        var set = new ProbeSet(gateway: SimulatedProbe.Silent(ProbeKind.Gateway));
        await using var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected()));

        await engine.StartAsync(settings);
        await Task.Delay(2000);

        var limit = StatisticsOptions.For(
            settings.IcmpInterval, settings.ProbeTimeout, settings.StatisticsWindow, TimeSpan.FromMinutes(15)).MaxOutstandingRequests;
        var stats = Stats(engine, ProbeKind.Gateway);

        Assert.InRange(set.Gateway.MaxActive, 8, limit);       // ~10 overlap at 100 ms / 1000 ms
        Assert.InRange(stats.Pending + stats.AwaitingOrdering, 0, limit);
        Assert.True(stats.Session.Failed > 0);
    }

    // ----- Lifecycle -------------------------------------------------------------------------

    [Fact]
    public async Task Stop_CancelsInFlightRequests_WithoutFalsePacketLoss()
    {
        var settings = EngineTest.FastSettings with { ProbeTimeout = TimeSpan.FromMilliseconds(1000) };
        var set = new ProbeSet(
            SimulatedProbe.Silent(ProbeKind.Gateway),
            SimulatedProbe.Silent(ProbeKind.Internet),
            SimulatedProbe.Silent(ProbeKind.Dns));
        await using var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected()));

        await engine.StartAsync(settings);
        await Task.Delay(450); // < 1000 ms: no request has timed out yet
        await engine.StopAsync();

        foreach (var kind in new[] { ProbeKind.Gateway, ProbeKind.Internet, ProbeKind.Dns })
        {
            var stats = Stats(engine, kind);
            Assert.Equal(0, stats.Session.Failed);
            Assert.True(stats.Cancelled > 0);
            Assert.Equal(0, stats.Pending);
            Assert.Equal(0, stats.AwaitingOrdering);
            Assert.Equal(stats.Sent, stats.Session.Completed + stats.Cancelled);
        }

        Assert.True(await EngineTest.Eventually(() => set.Gateway.Active == 0 && set.Internet.Active == 0 && set.Dns.Active == 0, 1000));
    }

    [Fact]
    public async Task AfterStop_NoProbeIsCalledAnymore()
    {
        var set = new ProbeSet();
        var network = new FakeNetwork(FakeNetwork.Connected());
        await using var engine = new MonitoringEngine(set.All, network);

        await engine.StartAsync(EngineTest.FastSettings);
        await Task.Delay(300);
        await engine.StopAsync();

        var calls = set.Gateway.Calls + set.Internet.Calls + set.Dns.Calls;
        await Task.Delay(400);

        Assert.Equal(calls, set.Gateway.Calls + set.Internet.Calls + set.Dns.Calls);
        Assert.Equal(MonitoringState.Stopped, engine.State);
        Assert.All(engine.GetSnapshot().Probes.Values, p => Assert.Equal(ProbeRunStatus.Stopped, p.Status));
        Assert.Equal(0, network.SubscriberCount);
    }

    [Fact]
    public async Task Start_WhileRunning_DoesNotCreateASecondSession()
    {
        var set = new ProbeSet();
        await using var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected()));

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => engine.StartAsync(EngineTest.FastSettings)));

        Assert.Single(results, r => r);
        Assert.False(await engine.StartAsync(EngineTest.FastSettings));
        Assert.All(engine.GetSnapshot().Probes.Values, p => Assert.Equal(1, p.ContextsStarted));
    }

    [Fact]
    public async Task StopThenStart_StartsAFreshSession_WithNewContexts()
    {
        var set = new ProbeSet();
        await using var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected()));

        await engine.StartAsync(EngineTest.FastSettings);
        Assert.True(await EngineTest.Eventually(() => Stats(engine, ProbeKind.Gateway).Session.Completed >= 3));
        await engine.StopAsync();
        var first = Stats(engine, ProbeKind.Gateway);

        Assert.True(await engine.StartAsync(EngineTest.FastSettings));
        var second = Stats(engine, ProbeKind.Gateway);

        Assert.NotEqual(first.Context.Id, second.Context.Id);
        Assert.True(second.Sent < first.Sent);
        Assert.True(engine.GetSnapshot().SessionStartedAt > first.StartedAt);
    }

    [Fact]
    public async Task Stop_IsIdempotent_AndDisposeStopsTheEngine()
    {
        var set = new ProbeSet();
        var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected()));

        await engine.StopAsync(); // never started
        await engine.StartAsync(EngineTest.FastSettings);
        await engine.StopAsync();
        await engine.StopAsync();
        await engine.StartAsync(EngineTest.FastSettings);
        await engine.DisposeAsync();

        Assert.Equal(MonitoringState.Stopped, engine.State);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => engine.StartAsync(EngineTest.FastSettings));
    }

    [Fact]
    public async Task SessionDuration_GrowsWhileRunning_AndFreezesAfterStop()
    {
        await using var engine = new MonitoringEngine(new ProbeSet().All, new FakeNetwork(FakeNetwork.Connected()));

        await engine.StartAsync(EngineTest.FastSettings);
        await Task.Delay(300);
        await engine.StopAsync();

        var frozen = engine.GetSnapshot().SessionDuration;
        await Task.Delay(200);

        Assert.True(frozen >= TimeSpan.FromMilliseconds(250));
        Assert.Equal(frozen, engine.GetSnapshot().SessionDuration);
    }

    // ----- Network disconnection, reconnection and context isolation ---------------------------

    [Fact]
    public async Task Disconnection_PausesProbes_WithoutProducingSamples()
    {
        var set = new ProbeSet();
        var network = new FakeNetwork(FakeNetwork.Connected());
        await using var engine = new MonitoringEngine(set.All, network);

        await engine.StartAsync(EngineTest.FastSettings);
        Assert.True(await EngineTest.Eventually(() => set.Gateway.Calls >= 3));

        network.Set(FakeNetwork.Disconnected());
        await Task.Delay(50);
        var calls = set.Gateway.Calls + set.Internet.Calls + set.Dns.Calls;
        await Task.Delay(500);

        Assert.Equal(calls, set.Gateway.Calls + set.Internet.Calls + set.Dns.Calls);
        foreach (var probe in engine.GetSnapshot().Probes.Values)
        {
            Assert.Equal(ProbeRunStatus.Idle, probe.Status);
            Assert.Equal(ProbeIdleReason.NetworkDisconnected, probe.IdleReason);
            Assert.True(probe.StatisticsFromEndedContext);
            Assert.Equal(0, probe.Statistics!.Session.Failed); // in-flight requests were cancelled, not lost
        }
    }

    [Fact]
    public async Task Reconnection_StartsNewContexts_WithFreshStatistics()
    {
        var set = new ProbeSet();
        var network = new FakeNetwork(FakeNetwork.Connected());
        await using var engine = new MonitoringEngine(set.All, network);

        await engine.StartAsync(EngineTest.FastSettings);
        Assert.True(await EngineTest.Eventually(() => Stats(engine, ProbeKind.Gateway).Session.Completed >= 5));
        var before = Stats(engine, ProbeKind.Gateway);

        network.Set(FakeNetwork.Disconnected());
        network.Set(FakeNetwork.Connected()); // same adapter, same addresses
        var after = Stats(engine, ProbeKind.Gateway);

        Assert.NotEqual(before.Context.Id, after.Context.Id);
        Assert.True(after.Session.Completed < before.Session.Completed);
        Assert.Equal(2, engine.GetSnapshot().Probes[ProbeKind.Gateway].ContextsStarted);
        Assert.True(await EngineTest.Eventually(() => Stats(engine, ProbeKind.Gateway).Session.Completed >= 1));
        Assert.Equal(ProbeRunStatus.Active, engine.GetSnapshot().Probes[ProbeKind.Gateway].Status);
    }

    [Fact]
    public async Task DnsServerChange_OnlyRestartsTheDnsContext()
    {
        var network = new FakeNetwork(FakeNetwork.Connected());
        await using var engine = new MonitoringEngine(new ProbeSet().All, network);

        await engine.StartAsync(EngineTest.FastSettings);
        var gateway = Stats(engine, ProbeKind.Gateway).Context.Id;
        var internet = Stats(engine, ProbeKind.Internet).Context.Id;
        var dns = Stats(engine, ProbeKind.Dns).Context.Id;

        network.Set(FakeNetwork.Connected(dns: "8.8.8.8"));

        Assert.Equal(gateway, Stats(engine, ProbeKind.Gateway).Context.Id);
        Assert.Equal(internet, Stats(engine, ProbeKind.Internet).Context.Id);
        Assert.NotEqual(dns, Stats(engine, ProbeKind.Dns).Context.Id);
        Assert.Equal("8.8.8.8", Stats(engine, ProbeKind.Dns).Context.Target);
    }

    [Fact]
    public async Task ResultsOfAnEndedContext_NeverReachTheNewContext()
    {
        // 250 ms replies at 100 ms: several requests are in flight when the gateway changes.
        var set = new ProbeSet(gateway: SimulatedProbe.Responding(ProbeKind.Gateway, latencyMs: 250));
        var network = new FakeNetwork(FakeNetwork.Connected(gateway: "192.168.1.1"));
        await using var engine = new MonitoringEngine(set.All, network);

        await engine.StartAsync(EngineTest.FastSettings with { ProbeTimeout = TimeSpan.FromMilliseconds(1000) });
        Assert.True(await EngineTest.Eventually(() => set.Gateway.Calls >= 4));

        network.Set(FakeNetwork.Connected(gateway: "192.168.1.254"));
        await Task.Delay(800);
        await engine.StopAsync();

        var current = Stats(engine, ProbeKind.Gateway);
        Assert.Equal("192.168.1.254", current.Context.Target);

        // Every request accounted for in the new context was sent in the new context.
        var sentInNewContext = set.Gateway.Requests.Count(r => r.Context.Id == current.Context.Id);
        Assert.Equal(sentInNewContext, current.Session.Completed + current.Cancelled);
        Assert.All(
            set.Gateway.Requests.Where(r => r.Context.Id == current.Context.Id),
            r => Assert.Equal("192.168.1.254", r.Context.Target));
    }

    [Fact]
    public async Task NoDefaultGateway_IdlesOnlyTheGatewayProbe()
    {
        var set = new ProbeSet();
        await using var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected(gateway: null)));

        await engine.StartAsync(EngineTest.FastSettings);
        Assert.True(await EngineTest.Eventually(() => set.Internet.Calls >= 3));

        var gateway = engine.GetSnapshot().Probes[ProbeKind.Gateway];
        Assert.Equal(ProbeRunStatus.Idle, gateway.Status);
        Assert.Equal(ProbeIdleReason.NoDefaultGateway, gateway.IdleReason);
        Assert.Null(gateway.Statistics);
        Assert.Equal(0, set.Gateway.Calls);
    }

    [Fact]
    public async Task GatewayOverride_IsProbedEvenWithoutAdapterGateway()
    {
        var set = new ProbeSet();
        await using var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected(gateway: null)));

        await engine.StartAsync(EngineTest.FastSettings with { GatewayTargetOverride = "10.1.1.1" });
        Assert.True(await EngineTest.Eventually(() => set.Gateway.Calls >= 2));

        Assert.All(set.Gateway.Requests, r => Assert.Equal("10.1.1.1", r.Context.Target));
    }

    [Fact]
    public async Task DisabledProbe_IsNeverCalled()
    {
        var set = new ProbeSet();
        await using var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected()));

        await engine.StartAsync(EngineTest.FastSettings with { DnsProbeEnabled = false });
        Assert.True(await EngineTest.Eventually(() => set.Gateway.Calls >= 3));

        Assert.Equal(0, set.Dns.Calls);
        Assert.Equal(ProbeRunStatus.Disabled, engine.GetSnapshot().Probes[ProbeKind.Dns].Status);
    }

    // ----- Robustness and provenance ---------------------------------------------------------------

    [Fact]
    public async Task ThrowingProbe_IsRecordedAsLocalError_AndMonitoringContinues()
    {
        var set = new ProbeSet(dns: SimulatedProbe.Throwing(ProbeKind.Dns));
        await using var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected()));

        await engine.StartAsync(EngineTest.FastSettings);
        Assert.True(await EngineTest.Eventually(() => set.Dns.Calls >= 2));

        var dns = engine.GetSnapshot().Probes[ProbeKind.Dns];
        Assert.True(dns.ProbeExceptions >= 1);
        Assert.Equal(ProbeOutcome.LocalError, dns.Statistics!.Latest!.Outcome);
        Assert.Equal(ProbeRunStatus.Active, dns.Status);
    }

    [Fact]
    public async Task SimulatedProbes_AreFlaggedInStatistics()
    {
        await using var engine = new MonitoringEngine(new ProbeSet().All, new FakeNetwork(FakeNetwork.Connected()));

        await engine.StartAsync(EngineTest.FastSettings);
        Assert.True(await EngineTest.Eventually(() => Stats(engine, ProbeKind.Gateway).Session.Completed >= 1));

        Assert.True(Stats(engine, ProbeKind.Gateway).ContainsSimulatedSamples);
    }

    [Fact]
    public async Task Events_DescribeSessionAndContextTransitions()
    {
        var events = new ConcurrentQueue<MonitoringEvent>();
        var network = new FakeNetwork(FakeNetwork.Connected());
        await using var engine = new MonitoringEngine(new ProbeSet().All, network);
        engine.EventRaised += (_, e) => events.Enqueue(e);
        engine.EventRaised += (_, _) => throw new InvalidOperationException("Faulty subscriber");

        await engine.StartAsync(EngineTest.FastSettings);
        network.Set(FakeNetwork.Disconnected());
        await engine.StopAsync();

        var list = events.ToList();
        Assert.Equal(MonitoringEventKind.SessionStarted, list[0].Kind);
        Assert.Equal(3, list.Count(e => e.Kind == MonitoringEventKind.ContextStarted));
        Assert.Equal(3, list.Count(e => e.Kind == MonitoringEventKind.ContextEnded));
        Assert.All(
            list.Where(e => e.Kind == MonitoringEventKind.ContextEnded),
            e => Assert.Equal(ProbeIdleReason.NetworkDisconnected, e.IdleReason));
        Assert.Equal(MonitoringEventKind.SessionStopped, list[^1].Kind);
    }
}
