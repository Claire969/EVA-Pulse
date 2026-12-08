using EvaPulse.Core.Models;
using EvaPulse.Platform.Windows.Tests.Support;

namespace EvaPulse.Platform.Windows.Tests;

/// <summary>The real DNS probe against a fake DNS server on 127.0.0.1 (no Internet needed).</summary>
public class DnsProbeTests
{
    [Fact]
    public async Task NoError_IsResolved_WithAMeasuredResponseTime()
    {
        await using var server = new FakeDnsServer(q => [FakeDnsServer.Reply(q)]);
        var probe = new DnsProbe(server.Port);

        var response = await probe.ExecuteAsync(FakeDnsServer.Request(), CancellationToken.None);

        Assert.Equal(ProbeOutcome.Success, response.Outcome);
        Assert.NotNull(response.RoundTripTime);
        Assert.Equal(0, response.DnsResponseCode);
        Assert.False(response.DnsUsedTcp);
    }

    [Theory]
    [InlineData(2, ProbeOutcome.DnsServerFailure)]
    [InlineData(3, ProbeOutcome.DnsNameError)]
    [InlineData(5, ProbeOutcome.DnsRefused)]
    [InlineData(4, ProbeOutcome.DnsOtherResponseError)]
    public async Task ErrorAnswers_AreResponses_ButNotResolutions(int rcode, ProbeOutcome expected)
    {
        await using var server = new FakeDnsServer(q => [FakeDnsServer.Reply(q, rcode)]);

        var response = await new DnsProbe(server.Port).ExecuteAsync(FakeDnsServer.Request(), CancellationToken.None);

        Assert.Equal(expected, response.Outcome);
        Assert.NotNull(response.RoundTripTime); // the server did answer
        Assert.Equal(rcode, response.DnsResponseCode);
    }

    [Fact]
    public async Task StrayAnswers_AreIgnored_AndTheRealAnswerIsAccepted()
    {
        await using var server = new FakeDnsServer(q => [FakeDnsServer.WrongId(q), FakeDnsServer.WrongQuestion(q), FakeDnsServer.Reply(q)]);

        var response = await new DnsProbe(server.Port).ExecuteAsync(FakeDnsServer.Request(), CancellationToken.None);

        Assert.Equal(ProbeOutcome.Success, response.Outcome);
    }

    [Fact]
    public async Task OnlyMismatchedAnswers_MeanTimeout()
    {
        await using var server = new FakeDnsServer(q => [FakeDnsServer.WrongId(q), FakeDnsServer.WrongQuestion(q)]);

        var response = await new DnsProbe(server.Port).ExecuteAsync(FakeDnsServer.Request(timeoutMs: 300), CancellationToken.None);

        Assert.Equal(ProbeOutcome.Timeout, response.Outcome);
        Assert.Null(response.RoundTripTime);
    }

    [Fact]
    public async Task SilentServer_IsATimeout_NotZeroLatency()
    {
        await using var server = new FakeDnsServer(_ => []);

        var response = await new DnsProbe(server.Port).ExecuteAsync(FakeDnsServer.Request(timeoutMs: 300), CancellationToken.None);

        Assert.Equal(ProbeOutcome.Timeout, response.Outcome);
        Assert.Null(response.RoundTripTime);
        Assert.Equal(1, server.QueriesReceived);
    }

    [Fact]
    public async Task TruncatedAnswer_IsRetriedOverTcp()
    {
        await using var server = new FakeDnsServer(q => [FakeDnsServer.Reply(q, truncated: true)], q => FakeDnsServer.Reply(q));

        var response = await new DnsProbe(server.Port).ExecuteAsync(FakeDnsServer.Request(), CancellationToken.None);

        Assert.Equal(ProbeOutcome.Success, response.Outcome);
        Assert.True(response.DnsUsedTcp);
    }

    [Fact]
    public async Task TruncatedAnswer_TcpAnswerKeepsItsRcode()
    {
        await using var server = new FakeDnsServer(q => [FakeDnsServer.Reply(q, truncated: true)], q => FakeDnsServer.Reply(q, rcode: 2));

        var response = await new DnsProbe(server.Port).ExecuteAsync(FakeDnsServer.Request(), CancellationToken.None);

        Assert.Equal(ProbeOutcome.DnsServerFailure, response.Outcome);
        Assert.True(response.DnsUsedTcp);
    }

    [Fact]
    public async Task TruncatedAnswer_WithoutTcp_IsTruncatedTcpFailed()
    {
        await using var server = new FakeDnsServer(q => [FakeDnsServer.Reply(q, truncated: true)]); // no TCP listener

        var response = await new DnsProbe(server.Port).ExecuteAsync(FakeDnsServer.Request(), CancellationToken.None);

        Assert.Equal(ProbeOutcome.DnsTruncatedTcpFailed, response.Outcome);
        Assert.NotNull(response.RoundTripTime); // the server responded over UDP
    }

    [Fact]
    public async Task UnusableSourceAddress_IsALocalError_NeverAFallback()
    {
        await using var server = new FakeDnsServer(q => [FakeDnsServer.Reply(q)]);

        // 192.0.2.55 (TEST-NET-1) is not an address of this computer: binding must fail.
        var response = await new DnsProbe(server.Port).ExecuteAsync(FakeDnsServer.Request(source: "192.0.2.55"), CancellationToken.None);

        Assert.Equal(ProbeOutcome.LocalError, response.Outcome);
        Assert.Equal(0, server.QueriesReceived);
    }

    [Fact]
    public async Task ClosedPort_IsNotReportedAsSuccess()
    {
        int closedPort;
        await using (var temporary = new FakeDnsServer(_ => []))
        {
            closedPort = temporary.Port;
        }

        var response = await new DnsProbe(closedPort).ExecuteAsync(FakeDnsServer.Request(timeoutMs: 300), CancellationToken.None);

        // Windows reports the ICMP "port unreachable" as a connection reset.
        Assert.Contains(response.Outcome, new[] { ProbeOutcome.IcmpUnreachable, ProbeOutcome.Timeout });
        Assert.Null(response.RoundTripTime);
    }

    [Fact]
    public async Task EngineCancellation_IsPropagated()
    {
        await using var server = new FakeDnsServer(_ => []);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await new DnsProbe(server.Port).ExecuteAsync(FakeDnsServer.Request(timeoutMs: 5000), cts.Token));
    }
}
