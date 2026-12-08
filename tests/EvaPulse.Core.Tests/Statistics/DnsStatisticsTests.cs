using EvaPulse.Core.Models;
using EvaPulse.Core.Tests.Support;

namespace EvaPulse.Core.Tests.Statistics;

/// <summary>
/// Requirement 4: DNS server responsiveness is distinguished from successful resolution.
/// </summary>
public class DnsStatisticsTests
{
    private const int Precision = 9;

    [Fact]
    public void ServerResponses_AreCountedSeparatelyFromResolutions()
    {
        var ctx = Probe.Context(ProbeKind.Dns);
        var engine = Probe.Engine(ctx);

        Probe.Feed(
            engine,
            Probe.Result(ctx, 1, ProbeOutcome.Success, 5),
            Probe.Result(ctx, 2, ProbeOutcome.DnsNameError, 6),
            Probe.Result(ctx, 3, ProbeOutcome.DnsServerFailure, 7),
            Probe.Timeout(ctx, 4));

        var session = engine.GetSnapshot().Session;

        Assert.Equal(4, session.Completed);
        Assert.Equal(1, session.Succeeded);            // resolved
        Assert.Equal(3, session.Failed);               // DNS query failures
        Assert.Equal(3, session.TargetResponses);      // server answered
        Assert.Equal(1, session.NoResponse);           // server silent
        Assert.Equal(75, session.FailurePercent!.Value, Precision);
        Assert.Equal(25, session.NoResponsePercent!.Value, Precision);

        // Response time covers every server answer, including error answers.
        Assert.Equal(3, session.Latency!.SampleCount);
        Assert.Equal(5, session.Latency.MinimumMs, Precision);
        Assert.Equal(7, session.Latency.MaximumMs, Precision);
    }

    [Fact]
    public void RespondingServer_WithFailingResolution_IsNotReportedAsUnresponsive()
    {
        var ctx = Probe.Context(ProbeKind.Dns);
        var engine = Probe.Engine(ctx);

        Probe.Feed(
            engine,
            Probe.Result(ctx, 1, ProbeOutcome.DnsServerFailure, 30),
            Probe.Result(ctx, 2, ProbeOutcome.DnsRefused, 31),
            Probe.Result(ctx, 3, ProbeOutcome.DnsServerFailure, 32));

        var snapshot = engine.GetSnapshot();
        Assert.Equal(3, snapshot.ConsecutiveFailures);
        Assert.Equal(0, snapshot.ConsecutiveNoResponse);
        Assert.Equal(0, snapshot.Session.NoResponse);
    }

    [Fact]
    public void TruncatedReply_WithFailedTcpRetry_CountsAsResponseButFailedResolution()
    {
        var ctx = Probe.Context(ProbeKind.Dns);
        var engine = Probe.Engine(ctx);

        Probe.Feed(engine, Probe.Result(ctx, 1, ProbeOutcome.DnsTruncatedTcpFailed, 12));

        var session = engine.GetSnapshot().Session;
        Assert.Equal(1, session.TargetResponses);
        Assert.Equal(1, session.Failed);
    }

    [Fact]
    public void SilentServer_IsReportedAsNoResponse()
    {
        var ctx = Probe.Context(ProbeKind.Dns);
        var engine = Probe.Engine(ctx);

        Probe.Feed(engine, Probe.Timeout(ctx, 1), Probe.Timeout(ctx, 2), Probe.Timeout(ctx, 3));

        var snapshot = engine.GetSnapshot();
        Assert.Equal(3, snapshot.ConsecutiveNoResponse);
        Assert.Equal(100, snapshot.Session.NoResponsePercent!.Value, Precision);
        Assert.Null(snapshot.Session.Latency);
    }

    [Theory]
    [InlineData(ProbeOutcome.Success, true, true)]
    [InlineData(ProbeOutcome.DnsNameError, true, false)]
    [InlineData(ProbeOutcome.DnsServerFailure, true, false)]
    [InlineData(ProbeOutcome.DnsRefused, true, false)]
    [InlineData(ProbeOutcome.DnsOtherResponseError, true, false)]
    [InlineData(ProbeOutcome.DnsTruncatedTcpFailed, true, false)]
    [InlineData(ProbeOutcome.Timeout, false, false)]
    [InlineData(ProbeOutcome.IcmpUnreachable, false, false)]
    [InlineData(ProbeOutcome.LocalError, false, false)]
    [InlineData(ProbeOutcome.Cancelled, false, false)]
    public void OutcomeClassification(ProbeOutcome outcome, bool isTargetResponse, bool isSuccess)
    {
        Assert.Equal(isTargetResponse, outcome.IsTargetResponse());
        Assert.Equal(isSuccess, outcome.IsSuccess());
        Assert.Equal(outcome != ProbeOutcome.Cancelled, outcome.IsCompletedAttempt());
        Assert.Equal(!isSuccess && outcome != ProbeOutcome.Cancelled, outcome.IsFailure());
    }
}
