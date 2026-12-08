using EvaPulse.Core.Statistics;
using EvaPulse.Core.Tests.Support;

namespace EvaPulse.Core.Tests.Statistics;

/// <summary>Bounded in-flight requests and bounded sample storage.</summary>
public class BoundedConcurrencyTests
{
    [Fact]
    public void Sends_AreRefused_WhenOutstandingLimitIsReached_AndCountedAsSkipped()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx, options: new StatisticsOptions { MaxOutstandingRequests = 2 });

        Assert.True(engine.TryRegisterSent(1, Probe.SentAt(1)));
        Assert.True(engine.TryRegisterSent(2, Probe.SentAt(2)));
        Assert.False(engine.TryRegisterSent(3, Probe.SentAt(3)));

        var snapshot = engine.GetSnapshot();
        Assert.Equal(2, snapshot.Sent);
        Assert.Equal(1, snapshot.Skipped);
        Assert.Equal(0, snapshot.Session.Failed); // a skipped slot is not loss

        // The refused sequence number can be used once a slot frees up.
        engine.RecordResult(Probe.Ok(ctx, 1, 5));
        Assert.True(engine.TryRegisterSent(3, Probe.SentAt(3)));
    }

    [Fact]
    public void ResultsAwaitingOrdering_CountTowardsTheLimit()
    {
        var ctx = Probe.Context();
        var engine = Probe.Engine(ctx, options: new StatisticsOptions { MaxOutstandingRequests = 3 });
        Assert.True(engine.TryRegisterSent(1, Probe.SentAt(1)));
        Assert.True(engine.TryRegisterSent(2, Probe.SentAt(2)));
        Assert.True(engine.TryRegisterSent(3, Probe.SentAt(3)));
        engine.RecordResult(Probe.Ok(ctx, 2, 5));
        engine.RecordResult(Probe.Ok(ctx, 3, 5));

        // #1 still in flight, #2 and #3 held: memory stays bounded.
        Assert.False(engine.TryRegisterSent(4, Probe.SentAt(4)));
    }

    [Fact]
    public void Options_For_DefaultSettings()
    {
        var options = StatisticsOptions.For(
            interval: TimeSpan.FromMilliseconds(200),
            timeout: TimeSpan.FromMilliseconds(1000),
            rollingWindow: TimeSpan.FromMinutes(1),
            retainedHistory: TimeSpan.FromMinutes(15));

        Assert.Equal(4_500 + StatisticsOptions.CapacityMargin, options.SampleCapacity);
        Assert.Equal(12, options.MaxOutstandingRequests); // 5 overlapping × 2 + 2
        Assert.Equal(TimeSpan.FromMinutes(1), options.RollingWindow);
    }

    [Fact]
    public void Options_For_FastestInterval_AndLongestHistory()
    {
        var options = StatisticsOptions.For(
            TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(1000), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(15));

        Assert.Equal(9_000 + StatisticsOptions.CapacityMargin, options.SampleCapacity);
        Assert.Equal(22, options.MaxOutstandingRequests);
    }

    [Fact]
    public void Options_For_IsCapped()
    {
        var options = StatisticsOptions.For(
            TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromHours(24));

        Assert.Equal(StatisticsOptions.MaximumSampleCapacity, options.SampleCapacity);
        Assert.Equal(256, options.MaxOutstandingRequests);
    }

    [Fact]
    public void Options_Validate_RejectsInvalidValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new StatisticsOptions { SampleCapacity = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new StatisticsOptions { MaxOutstandingRequests = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new StatisticsOptions { RollingWindow = TimeSpan.Zero }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => Probe.Engine(Probe.Context(), options: new StatisticsOptions { SampleCapacity = -5 }));
    }

    [Fact]
    public void LongSession_KeepsMemoryBounded()
    {
        var ctx = Probe.Context();
        var clock = new FakeClock();
        var options = new StatisticsOptions { SampleCapacity = 500 };
        var engine = Probe.Engine(ctx, clock, options);

        // 8 hours at 100 ms.
        const long total = 288_000;
        for (long seq = 1; seq <= total; seq++)
        {
            var sentAt = TimeSpan.FromMilliseconds(100 * seq);
            Assert.True(engine.TryRegisterSent(seq, sentAt));
            engine.RecordResult(Probe.Ok(ctx, seq, 2, sentAt));
        }

        clock.Elapsed = TimeSpan.FromMilliseconds(100 * total);
        var snapshot = engine.GetSnapshot();

        Assert.Equal(total, snapshot.Session.Completed);
        Assert.Equal(500, engine.GetSamplesSince(TimeSpan.Zero).Count);
        Assert.Equal(0, snapshot.AwaitingOrdering);
    }
}
