using System.Collections.Concurrent;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Tests.Support;

namespace EvaPulse.Core.Tests.Monitoring;

/// <summary>Controllable native power notifications.</summary>
internal sealed class FakePower : IPowerEventSource
{
    public event EventHandler<PowerEvent>? PowerChanged;

    public int SubscriberCount => PowerChanged?.GetInvocationList().Length ?? 0;

    public void Raise(PowerEvent power) => PowerChanged?.Invoke(this, power);
}

/// <summary>Native suspend / resume handling (Phase 4).</summary>
[Collection(TimingCollection.Name)]
public class MonitoringEnginePowerTests
{
    [Fact]
    public async Task Resume_StartsFreshContexts_AndIsReportedAsARealResume()
    {
        var power = new FakePower();
        var events = new ConcurrentQueue<MonitoringEvent>();
        var network = new FakeNetwork(FakeNetwork.Connected());
        await using var engine = new MonitoringEngine(new ProbeSet().All, network, TimeProvider.System, power);
        engine.EventRaised += (_, e) => events.Enqueue(e);

        await engine.StartAsync(EngineTest.FastSettings);
        Assert.True(await EngineTest.Eventually(() => engine.GetSnapshot().Probes[ProbeKind.Gateway].Statistics!.Session.Completed >= 3));
        var before = engine.GetSnapshot().Probes[ProbeKind.Gateway].Statistics!.Context.Id;

        power.Raise(PowerEvent.Suspending);
        power.Raise(PowerEvent.Resumed);

        var after = engine.GetSnapshot().Probes[ProbeKind.Gateway];
        Assert.NotEqual(before, after.Statistics!.Context.Id);
        Assert.Equal(2, after.ContextsStarted);
        Assert.Contains(events, e => e.Kind == MonitoringEventKind.SystemSuspending);
        Assert.Contains(events, e => e.Kind == MonitoringEventKind.SystemResumed);
    }

    [Fact]
    public async Task PowerEvents_AreIgnoredWhenStopped_AndUnsubscribedOnStop()
    {
        var power = new FakePower();
        await using var engine = new MonitoringEngine(new ProbeSet().All, new FakeNetwork(FakeNetwork.Connected()), TimeProvider.System, power);

        Assert.Equal(0, power.SubscriberCount);
        await engine.StartAsync(EngineTest.FastSettings);
        Assert.Equal(1, power.SubscriberCount);
        await engine.StopAsync();
        Assert.Equal(0, power.SubscriberCount);

        power.Raise(PowerEvent.Resumed); // must not throw nor restart anything
        Assert.Equal(MonitoringState.Stopped, engine.State);
    }
}
