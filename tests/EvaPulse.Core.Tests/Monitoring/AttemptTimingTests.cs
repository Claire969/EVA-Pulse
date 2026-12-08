using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Tests.Support;

namespace EvaPulse.Core.Tests.Monitoring;

/// <summary>Timing rules (deterministic, no real time).</summary>
public class AttemptTimingTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(1000);

    [Fact]
    public void ReplyWithinTheTimeout_KeepsItsOutcome()
    {
        Assert.Equal(ProbeOutcome.Success, AttemptTiming.OutcomeOf(ProbeResponse.Success(TimeSpan.FromMilliseconds(999)), Timeout));
        Assert.Equal(ProbeOutcome.Success, AttemptTiming.OutcomeOf(ProbeResponse.Success(Timeout), Timeout));
    }

    [Fact]
    public void ReplyAfterTheTimeout_IsATimeout()
    {
        Assert.Equal(ProbeOutcome.Timeout, AttemptTiming.OutcomeOf(ProbeResponse.Success(TimeSpan.FromMilliseconds(1001)), Timeout));
        Assert.Equal(ProbeOutcome.Timeout,
            AttemptTiming.OutcomeOf(ProbeResponse.Responded(ProbeOutcome.DnsServerFailure, TimeSpan.FromSeconds(2)), Timeout));
    }

    [Fact]
    public void HardDeadline_IsTimeoutPlus250Ms()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(1250), AttemptTiming.HardDeadline(Timeout));
    }

    [Theory]
    [InlineData(ProbeOutcome.Timeout, 1_000, false)]   // normal timeout
    [InlineData(ProbeOutcome.Timeout, 3_000, false)]   // late, but within deadline + tolerance (3.25 s)
    [InlineData(ProbeOutcome.Timeout, 3_300, true)]    // the computer was suspended during the attempt
    [InlineData(ProbeOutcome.LocalError, 600_000, true)]
    [InlineData(ProbeOutcome.IcmpUnreachable, 600_000, true)]
    [InlineData(ProbeOutcome.Success, 600_000, false)] // a real answer is never discarded
    [InlineData(ProbeOutcome.DnsServerFailure, 600_000, false)]
    [InlineData(ProbeOutcome.Cancelled, 600_000, false)]
    public void FailuresSpanningASystemSuspend_AreNotLoss(ProbeOutcome outcome, int elapsedMs, bool interrupted)
    {
        Assert.Equal(interrupted, AttemptTiming.WasInterruptedBySuspend(outcome, TimeSpan.FromMilliseconds(elapsedMs), Timeout));
    }

    [Fact]
    public void ReportableGap_IgnoresOrdinaryJitter()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), AttemptTiming.ReportableGap(TimeSpan.FromMilliseconds(100)));
        Assert.Equal(TimeSpan.FromSeconds(2.5), AttemptTiming.ReportableGap(TimeSpan.FromMilliseconds(500)));
        Assert.Equal(TimeSpan.FromSeconds(5), AttemptTiming.ReportableGap(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Schedule_ReportsHowLateEachSlotRan()
    {
        var schedule = new ProbeSchedule(TimeSpan.Zero, TimeSpan.FromMilliseconds(200));

        schedule.Advance(TimeSpan.FromMilliseconds(15));
        Assert.Equal(TimeSpan.FromMilliseconds(15), schedule.LastLateness);

        // Resume after a 30 s sleep.
        schedule.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.FromSeconds(30) - TimeSpan.FromMilliseconds(200), schedule.LastLateness);
        Assert.True(schedule.LastLateness >= AttemptTiming.ReportableGap(schedule.Interval));

        schedule.Advance(schedule.NextDue - TimeSpan.FromMilliseconds(1));
        Assert.Equal(TimeSpan.Zero, schedule.LastLateness);
    }
}

/// <summary>Local errors versus packet loss in the statistics (design review).</summary>
public class LocalErrorStatisticsTests
{
    [Fact]
    public void LocalErrors_AreCountedApart_FromNetworkFailures()
    {
        var stats = Snap.Stats(ProbeKind.Internet,
        [
            ProbeOutcome.Success, ProbeOutcome.LocalError, ProbeOutcome.Timeout,
            ProbeOutcome.Success, ProbeOutcome.LocalError, ProbeOutcome.Success,
        ]).Session;

        Assert.Equal(6, stats.Completed);
        Assert.Equal(3, stats.Failed);
        Assert.Equal(2, stats.LocalErrors);
        Assert.Equal(4, stats.NetworkAttempts);
        Assert.Equal(25.0, stats.NetworkFailurePercent!.Value, 9);   // 1 timeout out of 4 sent on the network
        Assert.Equal(50.0, stats.FailurePercent!.Value, 9);          // all failures, local included
    }

    [Fact]
    public void ConsecutiveLocalErrors_AreTracked()
    {
        var snapshot = Snap.Stats(ProbeKind.Gateway,
            [ProbeOutcome.Timeout, ProbeOutcome.LocalError, ProbeOutcome.LocalError]);

        Assert.Equal(2, snapshot.ConsecutiveLocalErrors);
        Assert.Equal(3, snapshot.ConsecutiveFailures);
    }

    [Fact]
    public void SkippedSlot_IsNeitherSentNorLost()
    {
        var engine = Probe.Engine(Probe.Context());

        engine.RecordSkippedSlot();

        var snapshot = engine.GetSnapshot();
        Assert.Equal(1, snapshot.Skipped);
        Assert.Equal(0, snapshot.Sent);
        Assert.Equal(0, snapshot.Session.Failed);
    }
}
