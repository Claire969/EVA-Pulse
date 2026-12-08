using EvaPulse.Core.Models;
using EvaPulse.Core.Statistics;
using EvaPulse.Core.Tests.Support;

namespace EvaPulse.Core.Tests.Statistics;

public class StatisticsCalculationTests
{
    private const int Precision = 9;

    [Fact]
    public void NewEngine_HasNoFabricatedValues()
    {
        var engine = Probe.Engine(Probe.Context());

        var snapshot = engine.GetSnapshot();

        Assert.Equal(0, snapshot.Session.Completed);
        Assert.Null(snapshot.Session.Latency);
        Assert.Null(snapshot.Session.FailurePercent);
        Assert.Null(snapshot.Rolling.Latency);
        Assert.Null(snapshot.Latest);
        Assert.Equal(0, snapshot.Sent);
    }

    [Fact]
    public void MinAverageMaxJitter_AreComputedFromSuccessfulResponses()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);

        Probe.Feed(engine, Probe.Ok(ctx, 1, 10), Probe.Ok(ctx, 2, 20), Probe.Ok(ctx, 3, 30));

        var latency = engine.GetSnapshot().Session.Latency;
        Assert.NotNull(latency);
        Assert.Equal(3, latency.SampleCount);
        Assert.Equal(10, latency.MinimumMs, Precision);
        Assert.Equal(20, latency.AverageMs, Precision);
        Assert.Equal(30, latency.MaximumMs, Precision);
        Assert.NotNull(latency.JitterMs);
        Assert.Equal(10, latency.JitterMs.Value, Precision);
        Assert.Equal(2, latency.JitterPairCount);
    }

    [Fact]
    public void SubMillisecondPrecision_IsPreserved()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);

        Probe.Feed(engine, Probe.Ok(ctx, 1, 0.5), Probe.Ok(ctx, 2, 1.25));

        var latency = engine.GetSnapshot().Session.Latency!;
        Assert.Equal(0.5, latency.MinimumMs, Precision);
        Assert.Equal(0.875, latency.AverageMs, Precision);
        Assert.Equal(0.75, latency.JitterMs!.Value, Precision);
    }

    [Fact]
    public void Jitter_IsMeanAbsoluteDifference_OfConsecutiveSuccesses()
    {
        // RTT: 10, 50, 20, 20 → |40| + |30| + |0| = 70 / 3 pairs
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);

        Probe.Feed(engine, Probe.Ok(ctx, 1, 10), Probe.Ok(ctx, 2, 50), Probe.Ok(ctx, 3, 20), Probe.Ok(ctx, 4, 20));

        var latency = engine.GetSnapshot().Session.Latency!;
        Assert.Equal(70.0 / 3.0, latency.JitterMs!.Value, Precision);
        Assert.Equal(3, latency.JitterPairCount);
    }

    [Fact]
    public void Jitter_SkipsFailedRequests_BetweenSuccesses()
    {
        // 10, timeout, 30 → only one pair (10, 30): jitter 20.
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);

        Probe.Feed(engine, Probe.Ok(ctx, 1, 10), Probe.Timeout(ctx, 2), Probe.Ok(ctx, 3, 30));

        var latency = engine.GetSnapshot().Session.Latency!;
        Assert.Equal(20, latency.JitterMs!.Value, Precision);
        Assert.Equal(1, latency.JitterPairCount);
    }

    [Fact]
    public void Jitter_IsNull_WithASingleSample()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);

        Probe.Feed(engine, Probe.Ok(ctx, 1, 12));

        var latency = engine.GetSnapshot().Session.Latency!;
        Assert.Null(latency.JitterMs);
        Assert.Equal(0, latency.JitterPairCount);
    }

    [Fact]
    public void PacketLoss_CountsTimeoutsAndErrors()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);

        Probe.Feed(
            engine,
            Probe.Ok(ctx, 1, 10),
            Probe.Timeout(ctx, 2),
            Probe.Result(ctx, 3, ProbeOutcome.IcmpUnreachable),
            Probe.Result(ctx, 4, ProbeOutcome.LocalError));

        var session = engine.GetSnapshot().Session;
        Assert.Equal(4, session.Completed);
        Assert.Equal(1, session.Succeeded);
        Assert.Equal(3, session.Failed);
        Assert.Equal(75, session.FailurePercent!.Value, Precision);
        Assert.Equal(1, session.Latency!.SampleCount);
    }

    [Fact]
    public void Timeouts_NeverProduceLatencyValues()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);

        Probe.Feed(engine, Probe.Timeout(ctx, 1), Probe.Timeout(ctx, 2));

        var snapshot = engine.GetSnapshot();
        Assert.Equal(2, snapshot.Session.Failed);
        Assert.Null(snapshot.Session.Latency);
        Assert.Null(snapshot.Latest!.RoundTripTime);
    }

    [Fact]
    public void ProbeResult_RejectsLatencyOnTimeout_AndMissingLatencyOnSuccess()
    {
        var ctx = Probe.Context();

        Assert.Throws<ArgumentException>(() => Probe.Result(ctx, 1, ProbeOutcome.Timeout, rttMs: 0));
        Assert.Throws<ArgumentException>(() => Probe.Result(ctx, 1, ProbeOutcome.LocalError, rttMs: 5));
        Assert.Throws<ArgumentException>(() => Probe.Result(ctx, 1, ProbeOutcome.Success, rttMs: null));
        Assert.Throws<ArgumentOutOfRangeException>(() => Probe.Result(ctx, 1, ProbeOutcome.Success, rttMs: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Probe.Result(ctx, 0, ProbeOutcome.Success, rttMs: 1));
    }

    [Fact]
    public void PendingRequests_AreNotCountedAsLoss()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);

        Assert.True(engine.TryRegisterSent(1, Probe.SentAt(1)));
        Assert.True(engine.TryRegisterSent(2, Probe.SentAt(2)));
        Assert.True(engine.TryRegisterSent(3, Probe.SentAt(3)));
        engine.RecordResult(Probe.Ok(ctx, 1, 10));

        var snapshot = engine.GetSnapshot();
        Assert.Equal(3, snapshot.Sent);
        Assert.Equal(2, snapshot.Pending);
        Assert.Equal(1, snapshot.Session.Completed);
        Assert.Equal(0, snapshot.Session.Failed);
        Assert.Equal(0, snapshot.Session.FailurePercent!.Value, Precision);
    }

    [Fact]
    public void CancelledRequests_AreNotCountedAsLoss()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);

        Probe.Feed(engine, Probe.Ok(ctx, 1, 10), Probe.Cancelled(ctx, 2), Probe.Ok(ctx, 3, 12));

        var snapshot = engine.GetSnapshot();
        Assert.Equal(3, snapshot.Sent);
        Assert.Equal(1, snapshot.Cancelled);
        Assert.Equal(2, snapshot.Session.Completed);
        Assert.Equal(0, snapshot.Session.Failed);
        Assert.Equal(0, snapshot.ConsecutiveFailures);
    }

    [Fact]
    public void CancelAllPending_OnStop_CancelsWithoutLoss_AndReleasesHeldResults()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);

        Assert.True(engine.TryRegisterSent(1, Probe.SentAt(1)));
        Assert.True(engine.TryRegisterSent(2, Probe.SentAt(2)));
        Assert.True(engine.TryRegisterSent(3, Probe.SentAt(3)));
        engine.RecordResult(Probe.Ok(ctx, 3, 15)); // held: 1 and 2 still in flight

        Assert.Equal(1, engine.GetSnapshot().AwaitingOrdering);

        var cancelled = engine.CancelAllPending();

        var snapshot = engine.GetSnapshot();
        Assert.Equal(2, cancelled);
        Assert.Equal(2, snapshot.Cancelled);
        Assert.Equal(0, snapshot.Pending);
        Assert.Equal(0, snapshot.AwaitingOrdering);
        Assert.Equal(1, snapshot.Session.Completed);
        Assert.Equal(0, snapshot.Session.Failed);
    }

    [Fact]
    public void LateResult_AfterCancellation_IsRejectedAsDuplicate()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);
        Assert.True(engine.TryRegisterSent(1, Probe.SentAt(1)));
        engine.CancelAllPending();

        Assert.Equal(RecordStatus.Duplicate, engine.RecordResult(Probe.Timeout(ctx, 1)));
        Assert.Equal(0, engine.GetSnapshot().Session.Failed);
    }

    [Fact]
    public void ConsecutiveFailures_TrackTrailingRun_AndResetOnSuccess()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);

        Probe.Feed(engine, Probe.Ok(ctx, 1, 10), Probe.Timeout(ctx, 2), Probe.Timeout(ctx, 3), Probe.Timeout(ctx, 4));
        Assert.Equal(3, engine.GetSnapshot().ConsecutiveFailures);
        Assert.Equal(3, engine.GetSnapshot().ConsecutiveNoResponse);

        Probe.Feed(engine, Probe.Ok(ctx, 5, 10));
        Assert.Equal(0, engine.GetSnapshot().ConsecutiveFailures);
        Assert.Equal(0, engine.GetSnapshot().ConsecutiveNoResponse);
    }

    [Fact]
    public void SimulatedSamples_AreFlagged()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);

        Probe.Feed(engine, Probe.Ok(ctx, 1, 10));
        Assert.False(engine.GetSnapshot().ContainsSimulatedSamples);

        Probe.Feed(engine, Probe.Result(ctx, 2, ProbeOutcome.Success, 10, origin: SampleOrigin.Simulated));
        Assert.True(engine.GetSnapshot().ContainsSimulatedSamples);
    }

    [Fact]
    public void Counters_AlwaysBalance()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);
        for (long seq = 1; seq <= 6; seq++)
        {
            Assert.True(engine.TryRegisterSent(seq, Probe.SentAt(seq)));
        }

        engine.RecordResult(Probe.Ok(ctx, 2, 10));     // awaiting (1 pending)
        engine.RecordResult(Probe.Cancelled(ctx, 4));  // cancelled
        engine.RecordResult(Probe.Timeout(ctx, 5));    // awaiting

        var s = engine.GetSnapshot();
        Assert.Equal(s.Sent, s.Session.Completed + s.Cancelled + s.Pending + s.AwaitingOrdering);

        engine.RecordResult(Probe.Ok(ctx, 1, 10));
        s = engine.GetSnapshot();
        Assert.Equal(s.Sent, s.Session.Completed + s.Cancelled + s.Pending + s.AwaitingOrdering);
        Assert.Equal(2, s.Session.Completed); // 1 and 2; 3 still in flight blocks 5
        Assert.Equal(1, s.AwaitingOrdering);
    }
}
