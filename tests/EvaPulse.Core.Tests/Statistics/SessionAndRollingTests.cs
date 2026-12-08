using EvaPulse.Core.Models;
using EvaPulse.Core.Statistics;
using EvaPulse.Core.Tests.Support;

namespace EvaPulse.Core.Tests.Statistics;

/// <summary>
/// Requirement 2: session-wide statistics are cumulative and independent of the
/// bounded RingBuffer; rolling statistics cover the configured window only.
/// </summary>
public class SessionAndRollingTests
{
    private const int Precision = 9;

    private static void FeedOneSecondApart(StatisticsEngine engine, MonitoringContext ctx, int count, Func<long, double> rtt)
    {
        for (long seq = 1; seq <= count; seq++)
        {
            var sentAt = TimeSpan.FromSeconds(seq);
            Assert.True(engine.TryRegisterSent(seq, sentAt));
            engine.RecordResult(Probe.Ok(ctx, seq, rtt(seq), sentAt));
        }
    }

    [Fact]
    public void SessionStatistics_SurviveRingBufferEviction()
    {
        var ctx = Probe.Context();
        var clock = new FakeClock();
        var options = new StatisticsOptions { SampleCapacity = 10, RollingWindow = TimeSpan.FromSeconds(1000) };
        var engine = Probe.Engine(ctx, clock, options);

        // The lowest (1 ms) and highest (1000 ms) values are evicted from the 10-slot buffer.
        FeedOneSecondApart(engine, ctx, 1000, seq => seq);
        clock.Elapsed = TimeSpan.FromSeconds(1000);

        var snapshot = engine.GetSnapshot();
        Assert.Equal(1000, snapshot.Session.Completed);
        Assert.Equal(1, snapshot.Session.Latency!.MinimumMs, Precision);
        Assert.Equal(1000, snapshot.Session.Latency.MaximumMs, Precision);
        Assert.Equal(500.5, snapshot.Session.Latency.AverageMs, Precision);
        Assert.Equal(1, snapshot.Session.Latency.JitterMs!.Value, Precision);

        Assert.Equal(10, snapshot.Rolling.Completed);
        Assert.Equal(991, snapshot.Rolling.Latency!.MinimumMs, Precision);
    }

    [Fact]
    public void RollingStatistics_OnlyIncludeRequestsSentInsideTheWindow()
    {
        var ctx = Probe.Context();
        var clock = new FakeClock();
        var options = new StatisticsOptions { SampleCapacity = 1000, RollingWindow = TimeSpan.FromSeconds(10) };
        var engine = Probe.Engine(ctx, clock, options);

        FeedOneSecondApart(engine, ctx, 100, seq => seq);
        clock.Elapsed = TimeSpan.FromSeconds(100);

        var snapshot = engine.GetSnapshot();

        // Window [90 s, 100 s] → requests 90..100.
        Assert.Equal(11, snapshot.Rolling.Completed);
        Assert.Equal(90, snapshot.Rolling.Latency!.MinimumMs, Precision);
        Assert.Equal(100, snapshot.Rolling.Latency.MaximumMs, Precision);
        Assert.Equal(100, snapshot.Session.Completed);
        Assert.False(snapshot.RollingWindowTruncated);
    }

    [Fact]
    public void RollingStatistics_ReflectRecentLoss_WhileSessionKeepsHistory()
    {
        var ctx = Probe.Context();
        var clock = new FakeClock();
        var options = new StatisticsOptions { SampleCapacity = 1000, RollingWindow = TimeSpan.FromSeconds(10) };
        var engine = Probe.Engine(ctx, clock, options);

        for (long seq = 1; seq <= 100; seq++)
        {
            var sentAt = TimeSpan.FromSeconds(seq);
            Assert.True(engine.TryRegisterSent(seq, sentAt));
            engine.RecordResult(seq > 95 ? Probe.Timeout(ctx, seq, sentAt) : Probe.Ok(ctx, seq, 5, sentAt));
        }

        clock.Elapsed = TimeSpan.FromSeconds(100);
        var snapshot = engine.GetSnapshot();

        Assert.Equal(5.0 * 100 / 11, snapshot.Rolling.FailurePercent!.Value, Precision);
        Assert.Equal(5.0, snapshot.Session.FailurePercent!.Value, Precision);
    }

    [Fact]
    public void RollingWindowTruncated_WhenBufferCannotHoldTheWindow()
    {
        var ctx = Probe.Context();
        var clock = new FakeClock();
        var options = new StatisticsOptions { SampleCapacity = 5, RollingWindow = TimeSpan.FromSeconds(60) };
        var engine = Probe.Engine(ctx, clock, options);

        FeedOneSecondApart(engine, ctx, 20, seq => seq);
        clock.Elapsed = TimeSpan.FromSeconds(20);

        var snapshot = engine.GetSnapshot();
        Assert.True(snapshot.RollingWindowTruncated);
        Assert.Equal(5, snapshot.Rolling.Completed);
    }

    [Fact]
    public void RollingWindowNotTruncated_WhenOnlyOlderSamplesWereEvicted()
    {
        var ctx = Probe.Context();
        var clock = new FakeClock();
        var options = new StatisticsOptions { SampleCapacity = 5, RollingWindow = TimeSpan.FromSeconds(3) };
        var engine = Probe.Engine(ctx, clock, options);

        FeedOneSecondApart(engine, ctx, 20, seq => seq);
        clock.Elapsed = TimeSpan.FromSeconds(20);

        var snapshot = engine.GetSnapshot();
        Assert.False(snapshot.RollingWindowTruncated);
        Assert.Equal(4, snapshot.Rolling.Completed); // 17, 18, 19, 20
    }

    [Fact]
    public void Duration_IsMeasuredOnTheMonotonicClock()
    {
        var clock = new FakeClock { Elapsed = TimeSpan.FromSeconds(30) };
        var engine = Probe.Engine(Probe.Context(), clock);

        clock.Advance(TimeSpan.FromMinutes(2));
        clock.UtcNow = clock.UtcNow.AddHours(-1); // wall-clock change must not matter

        var snapshot = engine.GetSnapshot();
        Assert.Equal(TimeSpan.FromMinutes(2), snapshot.Duration);
    }

    [Fact]
    public void GetSamplesSince_ReturnsFinalizedSamplesInSendOrder()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx);

        Probe.Feed(engine, Probe.Ok(ctx, 2, 20), Probe.Ok(ctx, 1, 10), Probe.Timeout(ctx, 3));

        var samples = engine.GetSamplesSince(Probe.SentAt(2));

        Assert.Equal(2, samples.Count);
        Assert.Equal(2, samples[0].SequenceNumber);
        Assert.Equal(3, samples[1].SequenceNumber);
        Assert.False(samples[1].HasLatency);
    }
}
