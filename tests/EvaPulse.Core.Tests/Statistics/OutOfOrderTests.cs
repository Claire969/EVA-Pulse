using EvaPulse.Core.Models;
using EvaPulse.Core.Statistics;
using EvaPulse.Core.Tests.Support;

namespace EvaPulse.Core.Tests.Statistics;

/// <summary>
/// Requirement 1: out-of-order probe responses must be handled correctly.
/// With a 100 ms interval and a 1000 ms timeout, request #5 can answer before #4 times out.
/// </summary>
public class OutOfOrderTests
{
    private const int Precision = 9;

    [Fact]
    public void Jitter_UsesSendOrder_NotArrivalOrder()
    {
        // Send order RTT: #1=10, #2=50, #3=20 → |40|, |30| → jitter 35.
        // Arrival order 3, 1, 2 would give |10-20|, |50-10| → 25 if processed naively.
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);

        Probe.Feed(engine, Probe.Ok(ctx, 3, 20), Probe.Ok(ctx, 1, 10), Probe.Ok(ctx, 2, 50));

        var latency = engine.GetSnapshot().Session.Latency!;
        Assert.Equal(35, latency.JitterMs!.Value, Precision);
    }

    [Fact]
    public void LaterResults_AreHeld_UntilEarlierRequestsComplete()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);
        for (long seq = 1; seq <= 3; seq++)
        {
            Assert.True(engine.TryRegisterSent(seq, Probe.SentAt(seq)));
        }

        engine.RecordResult(Probe.Ok(ctx, 2, 10));
        engine.RecordResult(Probe.Ok(ctx, 3, 11));

        var held = engine.GetSnapshot();
        Assert.Equal(0, held.Session.Completed);
        Assert.Equal(2, held.AwaitingOrdering);
        Assert.Equal(1, held.Pending);

        engine.RecordResult(Probe.Timeout(ctx, 1));

        var released = engine.GetSnapshot();
        Assert.Equal(3, released.Session.Completed);
        Assert.Equal(1, released.Session.Failed);
        Assert.Equal(0, released.AwaitingOrdering);
        Assert.Equal(0, released.Pending);
    }

    [Fact]
    public void Latest_IsUpdatedImmediately_AndNotOverwrittenByOlderResult()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);
        Assert.True(engine.TryRegisterSent(1, Probe.SentAt(1)));
        Assert.True(engine.TryRegisterSent(2, Probe.SentAt(2)));

        engine.RecordResult(Probe.Ok(ctx, 2, 8));
        Assert.Equal(2, engine.GetSnapshot().Latest!.SequenceNumber);

        engine.RecordResult(Probe.Timeout(ctx, 1)); // arrives later but was sent earlier
        var latest = engine.GetSnapshot().Latest!;
        Assert.Equal(2, latest.SequenceNumber);
        Assert.Equal(ProbeOutcome.Success, latest.Outcome);
    }

    [Fact]
    public void ConsecutiveFailures_FollowSendOrder()
    {
        // Send order: OK, timeout, timeout. Arrival: #3, then #2 → still 2 consecutive failures.
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);

        Probe.Feed(engine, Probe.Ok(ctx, 1, 10), Probe.Timeout(ctx, 3), Probe.Timeout(ctx, 2));
        Assert.Equal(2, engine.GetSnapshot().ConsecutiveFailures);

        // A success sent before a failure but arriving after it must not reset the run.
        var ctx2 = Probe.Context();
        var engine2 = Probe.Engine(ctx2);
        Probe.Feed(engine2, Probe.Timeout(ctx2, 2), Probe.Ok(ctx2, 1, 10));
        Assert.Equal(1, engine2.GetSnapshot().ConsecutiveFailures);
    }

    [Fact]
    public void DuplicateAndUnknownResults_AreRejected_WithoutChangingStatistics()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);
        Probe.Feed(engine, Probe.Ok(ctx, 1, 10));

        Assert.Equal(RecordStatus.Duplicate, engine.RecordResult(Probe.Ok(ctx, 1, 99)));
        Assert.Equal(RecordStatus.UnknownSequence, engine.RecordResult(Probe.Ok(ctx, 42, 99)));

        var snapshot = engine.GetSnapshot();
        Assert.Equal(1, snapshot.Session.Completed);
        Assert.Equal(10, snapshot.Session.Latency!.MaximumMs, Precision);
        Assert.Equal(2, snapshot.Rejected);
    }

    [Fact]
    public void SequenceNumbers_MustStrictlyIncrease()
    {
        var engine = Probe.Engine(Probe.Context());
        Assert.True(engine.TryRegisterSent(5, Probe.SentAt(5)));

        Assert.Throws<ArgumentOutOfRangeException>(() => engine.TryRegisterSent(5, Probe.SentAt(5)));
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.TryRegisterSent(4, Probe.SentAt(4)));
    }

    [Fact]
    public void ConcurrentCompletions_InRandomOrder_MatchSequentialComputation()
    {
        const int count = 2_000;
        var ctx = Probe.Context();
        var options = new StatisticsOptions { MaxOutstandingRequests = count, SampleCapacity = count };
        var engine = Probe.Engine(ctx, options: options);

        static double Rtt(long seq) => (seq * 7 % 50) + 1 + (seq % 3 == 0 ? 0.25 : 0);
        static bool IsTimeout(long seq) => seq % 11 == 0;

        var results = new ProbeResult[count];
        for (long seq = 1; seq <= count; seq++)
        {
            Assert.True(engine.TryRegisterSent(seq, Probe.SentAt(seq)));
            results[seq - 1] = IsTimeout(seq) ? Probe.Timeout(ctx, seq) : Probe.Ok(ctx, seq, Rtt(seq));
        }

        var shuffled = results.OrderBy(_ => Random.Shared.Next()).ToArray();
        Parallel.ForEach(shuffled, r => Assert.Equal(RecordStatus.Accepted, engine.RecordResult(r)));

        // Expected values computed sequentially, in send order.
        double? previous = null;
        double jitterSum = 0;
        long pairs = 0;
        long successes = 0;
        for (long seq = 1; seq <= count; seq++)
        {
            if (IsTimeout(seq))
            {
                continue;
            }

            successes++;
            var rtt = Rtt(seq);
            if (previous is { } p)
            {
                jitterSum += Math.Abs(rtt - p);
                pairs++;
            }

            previous = rtt;
        }

        var snapshot = engine.GetSnapshot();
        Assert.Equal(count, snapshot.Session.Completed);
        Assert.Equal(successes, snapshot.Session.Succeeded);
        Assert.Equal(0, snapshot.AwaitingOrdering);
        Assert.Equal(0, snapshot.Pending);
        Assert.Equal(pairs, snapshot.Session.Latency!.JitterPairCount);
        Assert.Equal(jitterSum / pairs, snapshot.Session.Latency.JitterMs!.Value, 6);
    }
}
