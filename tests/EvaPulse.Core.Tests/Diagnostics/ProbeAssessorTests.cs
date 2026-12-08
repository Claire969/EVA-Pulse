using EvaPulse.Core.Diagnostics;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Tests.Support;
using static EvaPulse.Core.Tests.Support.Snap;

namespace EvaPulse.Core.Tests.Diagnostics;

/// <summary>Measured probe status (threshold 3, degraded 5 %, minimum 20 samples, 60 s window).</summary>
public class ProbeAssessorTests
{
    private static readonly DiagnosticOptions Options = DiagnosticOptions.Default;

    private static ProbeHealth HealthOf(ProbeSnapshot probe) => ProbeAssessor.Assess(probe, Options).Health;

    [Fact]
    public void DefaultOptions_MatchTheApprovedThresholds()
    {
        Assert.Equal(3, Options.ConsecutiveFailureThreshold);
        Assert.Equal(5.0, Options.DegradedFailurePercent);
        Assert.Equal(20, Options.DegradedMinimumSamples);
    }

    [Fact]
    public void Disabled_Stopped_Idle_AndNoData_AreReportedAsSuch()
    {
        Assert.Equal(ProbeHealth.Disabled, HealthOf(Build(ProbeKind.Dns, ProbeRunStatus.Disabled)));
        Assert.Equal(ProbeHealth.Stopped, HealthOf(Build(ProbeKind.Dns, ProbeRunStatus.Stopped)));
        Assert.Equal(ProbeHealth.WaitingForData, HealthOf(Build(ProbeKind.Dns, ProbeRunStatus.Active)));

        var idle = ProbeAssessor.Assess(Build(ProbeKind.Gateway, ProbeRunStatus.Idle, idleReason: ProbeIdleReason.NoDefaultGateway), Options);
        Assert.Equal(ProbeHealth.Idle, idle.Health);
        Assert.Equal("No IPv4 default gateway on this adapter", idle.Summary);
    }

    [Fact]
    public void TwoFailuresInARow_AreNotYetAnOutage()
    {
        // 60 successes then 2 timeouts: 2 / 62 = 3.2 %, below the 5 % "degraded" threshold,
        // so only the consecutive-failure rule is exercised (3 needed, 2 observed).
        var probe = Active(ProbeKind.Gateway, Repeat(ProbeOutcome.Success, 60).Concat(Repeat(ProbeOutcome.Timeout, 2)));

        var assessment = ProbeAssessor.Assess(probe, Options);

        Assert.Equal(ProbeHealth.Responding, assessment.Health);
        Assert.Contains("2 recent failure", assessment.Summary);
    }

    [Fact]
    public void TwoFailuresInARow_AboveFivePercent_AreDegraded_NotAnOutage()
    {
        // Same two consecutive failures, but 2 / 32 = 6.25 % with ≥ 20 samples: degraded, not "not responding".
        var probe = Active(ProbeKind.Gateway, Repeat(ProbeOutcome.Success, 30).Concat(Repeat(ProbeOutcome.Timeout, 2)));

        Assert.Equal(ProbeHealth.Degraded, HealthOf(probe));
    }

    [Fact]
    public void ThreeFailuresInARow_MeanNotResponding()
    {
        var assessment = ProbeAssessor.Assess(NotResponding(ProbeKind.Gateway), Options);

        Assert.Equal(ProbeHealth.NotResponding, assessment.Health);
        Assert.Equal("No response to the last 3 requests", assessment.Summary);
    }

    [Fact]
    public void Dns_ServerAnsweringWithErrors_IsResolutionFailing_NotSilent()
    {
        var servfail = Active(ProbeKind.Dns, Repeat(ProbeOutcome.Success, 30).Concat(Repeat(ProbeOutcome.DnsServerFailure, 3)));
        var silent = Active(ProbeKind.Dns, Repeat(ProbeOutcome.Success, 30).Concat(Repeat(ProbeOutcome.Timeout, 3)));

        Assert.Equal(ProbeHealth.DnsResolutionFailing, HealthOf(servfail));
        Assert.Equal(ProbeHealth.NotResponding, HealthOf(silent));
    }

    [Fact]
    public void LocalErrors_AreAProbeError_NotPacketLoss()
    {
        var probe = Active(ProbeKind.Internet, Repeat(ProbeOutcome.Success, 30).Concat(Repeat(ProbeOutcome.LocalError, 3)));

        var assessment = ProbeAssessor.Assess(probe, Options);

        Assert.Equal(ProbeHealth.LocalProbeError, assessment.Health);
        Assert.Contains("not packet loss", assessment.Summary);
    }

    [Fact]
    public void SuspendedSending_IsAProbeError()
    {
        var probe = Active(ProbeKind.Internet, Repeat(ProbeOutcome.Timeout, 2), sendingSuspended: true);

        Assert.Equal(ProbeHealth.LocalProbeError, HealthOf(probe));
    }

    [Fact]
    public void Degraded_RequiresTheMinimumSampleCount()
    {
        // 2 failures out of 19 requests = 10.5 %, but fewer than 20 samples: not degraded yet.
        var few = Active(ProbeKind.Gateway, Repeat(ProbeOutcome.Success, 8).Append(ProbeOutcome.Timeout)
            .Concat(Repeat(ProbeOutcome.Success, 8)).Append(ProbeOutcome.Timeout).Append(ProbeOutcome.Success));

        Assert.Equal(ProbeHealth.Responding, HealthOf(few));
    }

    [Fact]
    public void Degraded_At5Percent_WithEnoughSamples()
    {
        // 2 failures out of 40 = exactly 5 %.
        var probe = Active(ProbeKind.Gateway, Repeat(ProbeOutcome.Success, 19).Append(ProbeOutcome.Timeout)
            .Concat(Repeat(ProbeOutcome.Success, 19)).Append(ProbeOutcome.Timeout).Append(ProbeOutcome.Success).Skip(1));

        var assessment = ProbeAssessor.Assess(probe, Options);

        Assert.Equal(ProbeHealth.Degraded, assessment.Health);
        Assert.Equal(5.0, assessment.RollingNetworkFailurePercent!.Value, 9);
    }

    [Fact]
    public void BelowTheThreshold_IsNotDegraded()
    {
        // 1 failure out of 40 = 2.5 %.
        var probe = Active(ProbeKind.Gateway, Repeat(ProbeOutcome.Success, 20).Append(ProbeOutcome.Timeout).Concat(Repeat(ProbeOutcome.Success, 19)));

        Assert.Equal(ProbeHealth.Responding, HealthOf(probe));
    }

    [Fact]
    public void LocalErrors_DoNotMakeTheNetworkLookDegraded()
    {
        // 4 isolated local errors among 40 requests: 10 % "failed", but 0 % on the network.
        var outcomes = Enumerable.Range(0, 40).Select(n => n % 10 == 5 ? ProbeOutcome.LocalError : ProbeOutcome.Success);

        Assert.Equal(ProbeHealth.Responding, HealthOf(Active(ProbeKind.Gateway, outcomes)));
    }

    [Fact]
    public void Degraded_UsesOnlyTheRolling60SecondWindow()
    {
        // 100 requests with 10 failures in the first 20 s, then 300 clean requests (60 s at 200 ms).
        var early = Enumerable.Range(0, 100).Select(n => n % 10 == 0 ? ProbeOutcome.Timeout : ProbeOutcome.Success);
        var probe = Active(ProbeKind.Gateway, early.Concat(Repeat(ProbeOutcome.Success, 300)));

        Assert.Equal(ProbeHealth.Responding, HealthOf(probe));
        Assert.Equal(2.5, probe.Statistics!.Session.FailurePercent!.Value, 9);
        Assert.Equal(TimeSpan.FromSeconds(60), probe.Statistics.RollingWindow);
    }

    [Fact]
    public void EndedContextStatistics_AreMarkedStale()
    {
        var live = Build(ProbeKind.Gateway, ProbeRunStatus.Active, Stats(ProbeKind.Gateway, Repeat(ProbeOutcome.Success, 3)));
        var ended = Build(ProbeKind.Gateway, ProbeRunStatus.Idle, Stats(ProbeKind.Gateway, Repeat(ProbeOutcome.Success, 3)),
            ProbeIdleReason.NetworkDisconnected, fromEndedContext: true);
        var stopped = Build(ProbeKind.Gateway, ProbeRunStatus.Stopped, Stats(ProbeKind.Gateway, Repeat(ProbeOutcome.Success, 3)));

        Assert.False(live.StatisticsStale);
        Assert.True(ended.StatisticsStale);
        Assert.NotNull(ended.StatisticsEndedAtUtc);
        Assert.True(stopped.StatisticsStale);
    }
}
