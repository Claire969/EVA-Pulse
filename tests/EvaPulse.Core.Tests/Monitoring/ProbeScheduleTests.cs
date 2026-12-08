using EvaPulse.Core.Monitoring;

namespace EvaPulse.Core.Tests.Monitoring;

public class ProbeScheduleTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Anchor = TimeSpan.FromSeconds(10);

    [Fact]
    public void Slots_AreDueAtAnchorPlusMultiplesOfInterval()
    {
        var schedule = new ProbeSchedule(Anchor, Interval);

        Assert.Equal(Anchor, schedule.NextDue);
        Assert.Equal(0, schedule.Advance(Anchor));
        Assert.Equal(Anchor + Interval, schedule.NextDue);
        Assert.Equal(1, schedule.Advance(Anchor + Interval));
        Assert.Equal(Anchor + (Interval * 2), schedule.NextDue);
        Assert.Equal(0, schedule.MissedSlots);
    }

    [Fact]
    public void LateExecution_DoesNotAccumulateDrift()
    {
        // Every slot runs 37 ms late (timer resolution, slow thread pool...).
        var schedule = new ProbeSchedule(Anchor, Interval);
        var lateness = TimeSpan.FromMilliseconds(37);

        for (var i = 0; i < 100_000; i++)
        {
            schedule.Advance(schedule.NextDue + lateness);
        }

        // After 100 000 slots the next due time is still exactly on the grid.
        Assert.Equal(Anchor + TimeSpan.FromTicks(Interval.Ticks * 100_000), schedule.NextDue);
        Assert.Equal(0, schedule.MissedSlots);
    }

    [Fact]
    public void LatenessJustBelowOneInterval_SkipsNothing()
    {
        var schedule = new ProbeSchedule(Anchor, Interval);

        var slot = schedule.Advance(Anchor + Interval - TimeSpan.FromTicks(1));

        Assert.Equal(0, slot);
        Assert.Equal(0, schedule.MissedSlots);
        Assert.Equal(Anchor + Interval, schedule.NextDue);
    }

    [Fact]
    public void LatenessOfSeveralIntervals_SkipsMissedSlots_WithoutBurst()
    {
        var schedule = new ProbeSchedule(Anchor, Interval);

        // 450 ms late: slots 0 and 1 are missed, slot 2 (due at +400 ms) runs now.
        var slot = schedule.Advance(Anchor + TimeSpan.FromMilliseconds(450));

        Assert.Equal(2, slot);
        Assert.Equal(2, schedule.MissedSlots);
        Assert.Equal(Anchor + TimeSpan.FromMilliseconds(600), schedule.NextDue);
    }

    [Fact]
    public void SystemSleep_OfOneHour_ResumesOnTheGrid()
    {
        var schedule = new ProbeSchedule(Anchor, Interval);
        schedule.Advance(Anchor);

        var slot = schedule.Advance(Anchor + TimeSpan.FromHours(1) + TimeSpan.FromMilliseconds(50));

        Assert.Equal(18_000, slot);
        Assert.Equal(17_999, schedule.MissedSlots);
        Assert.Equal(Anchor + TimeSpan.FromHours(1) + Interval, schedule.NextDue);
    }

    [Fact]
    public void EarlyCall_ExecutesTheNextSlotOnly()
    {
        var schedule = new ProbeSchedule(Anchor, Interval);

        Assert.Equal(0, schedule.Advance(Anchor - TimeSpan.FromMilliseconds(5)));
        Assert.Equal(0, schedule.MissedSlots);
        Assert.Equal(1, schedule.NextSlot);
    }

    [Fact]
    public void Interval_MustBePositive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProbeSchedule(Anchor, TimeSpan.Zero));
    }
}
