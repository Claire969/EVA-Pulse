using EvaPulse.Core.Diagnostics;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Statistics;
using EvaPulse.Core.Tests.Support;

namespace EvaPulse.Core.Tests.Monitoring;

/// <summary>Engine behaviour added in Phase 3 (real time, simulated probes).</summary>
[Collection(TimingCollection.Name)]
public class MonitoringEnginePhase3Tests
{
    [Fact]
    public async Task ProbeIgnoringCancellation_CannotAccumulateAbandonedTasks()
    {
        // The probe never returns and ignores cancellation. Without a cap, a new task would be
        // abandoned every 100 ms forever. With the cap, calls stop once the limit is reached.
        var set = new ProbeSet(internet: SimulatedProbe.NeverCompleting(ProbeKind.Internet));
        await using var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected()));

        await engine.StartAsync(EngineTest.FastSettings);
        Assert.True(await EngineTest.Eventually(() => engine.GetSnapshot().Probes[ProbeKind.Internet].SendingSuspended));

        var callsWhenSuspended = set.Internet.Calls;
        await Task.Delay(1500);

        var probe = engine.GetSnapshot().Probes[ProbeKind.Internet];
        var limit = StatisticsOptionsLimit();
        Assert.InRange(set.Internet.Calls, limit, 2 * limit);       // bounded: at most limit + in-flight
        Assert.Equal(callsWhenSuspended, set.Internet.Calls);        // and no longer growing
        Assert.True(probe.Statistics!.Skipped > 0);                   // slots are skipped, not queued
        Assert.Equal(ProbeHealth.LocalProbeError, ProbeAssessor.Assess(probe, DiagnosticOptions.Default).Health);

        // The other probes are unaffected.
        Assert.True(engine.GetSnapshot().Probes[ProbeKind.Gateway].Statistics!.Session.Succeeded > 10);
    }

    [Fact]
    public async Task EndedContextStatistics_AreStaleAndDated()
    {
        var network = new FakeNetwork(FakeNetwork.Connected());
        await using var engine = new MonitoringEngine(new ProbeSet().All, network);

        await engine.StartAsync(EngineTest.FastSettings);
        Assert.True(await EngineTest.Eventually(() => engine.GetSnapshot().Probes[ProbeKind.Gateway].Statistics!.Session.Completed >= 3));
        Assert.False(engine.GetSnapshot().Probes[ProbeKind.Gateway].StatisticsStale);
        Assert.Null(engine.GetSnapshot().Probes[ProbeKind.Gateway].StatisticsEndedAtUtc);

        network.Set(FakeNetwork.Disconnected());

        var idle = engine.GetSnapshot().Probes[ProbeKind.Gateway];
        Assert.True(idle.StatisticsStale);
        Assert.NotNull(idle.StatisticsEndedAtUtc);

        network.Set(FakeNetwork.Connected());
        await engine.StopAsync();

        var stopped = engine.GetSnapshot().Probes[ProbeKind.Gateway];
        Assert.True(stopped.StatisticsStale);
        Assert.NotNull(stopped.StatisticsEndedAtUtc);
    }

    [Fact]
    public async Task Diagnosis_OfARunningEngine_IsOperational()
    {
        await using var engine = new MonitoringEngine(new ProbeSet().All, new FakeNetwork(FakeNetwork.Connected()));
        var diagnostics = new DiagnosticEngine(DiagnosticOptions.From(EngineTest.FastSettings));

        Assert.Equal(NetworkDiagnosis.MonitoringStopped, diagnostics.Evaluate(engine.GetSnapshot()).Diagnosis);

        await engine.StartAsync(EngineTest.FastSettings);
        Assert.True(await EngineTest.Eventually(() =>
            diagnostics.Evaluate(engine.GetSnapshot()).Diagnosis == NetworkDiagnosis.Operational));
    }

    private static int StatisticsOptionsLimit() =>
        StatisticsOptions.For(
            TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(300), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(15)).MaxOutstandingRequests;
}
