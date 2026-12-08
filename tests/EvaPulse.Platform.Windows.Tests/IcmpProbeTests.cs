using System.Net;
using System.Net.Sockets;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;

namespace EvaPulse.Platform.Windows.Tests;

/// <summary>The real ICMP probe (IcmpSendEcho2Ex / Icmp6SendEcho2) on loopback — no Internet needed.</summary>
public class IcmpProbeTests
{
    private static ProbeRequest Request(string target, string? source, int timeoutMs = 1000) => new(
        MonitoringContext.Create(ProbeKind.Gateway, "loopback", "Loopback", source is null ? null : IPAddress.Parse(source), target, source is not null),
        1,
        TimeSpan.FromMilliseconds(timeoutMs));

    [Fact]
    public async Task IPv4Loopback_Answers()
    {
        using var probe = new IcmpProbe(ProbeKind.Gateway);

        var response = await probe.ExecuteAsync(Request("127.0.0.1", "127.0.0.1"), CancellationToken.None);

        Assert.Equal(ProbeOutcome.Success, response.Outcome);
        Assert.InRange(response.RoundTripTime!.Value, TimeSpan.Zero, TimeSpan.FromMilliseconds(1000));
    }

    [Fact]
    public async Task IPv6Loopback_Answers()
    {
        if (!Socket.OSSupportsIPv6)
        {
            return; // IPv6 disabled on this machine: nothing to test
        }

        using var probe = new IcmpProbe(ProbeKind.Internet);

        var response = await probe.ExecuteAsync(Request("::1", "::1"), CancellationToken.None);

        Assert.Equal(ProbeOutcome.Success, response.Outcome);
        Assert.NotNull(response.RoundTripTime);
    }

    [Fact]
    public async Task UnusableSourceAddress_FailsLocally_NeverFallsBack()
    {
        using var probe = new IcmpProbe(ProbeKind.Gateway);

        // 192.0.2.55 is not an address of this computer: Windows must refuse to send from it.
        var response = await probe.ExecuteAsync(Request("127.0.0.1", "192.0.2.55"), CancellationToken.None);

        Assert.NotEqual(ProbeOutcome.Success, response.Outcome);
        Assert.Null(response.RoundTripTime);
    }

    [Fact]
    public async Task AddressFamilyMismatch_IsALocalError()
    {
        using var probe = new IcmpProbe(ProbeKind.Internet);

        var response = await probe.ExecuteAsync(Request("::1", "127.0.0.1"), CancellationToken.None);

        Assert.Equal(ProbeOutcome.LocalError, response.Outcome);
    }

    [Fact]
    public async Task ConcurrentRequests_AllComplete_AndReleaseNativeResources()
    {
        using var probe = new IcmpProbe(ProbeKind.Gateway);

        var responses = await Task.WhenAll(Enumerable.Range(0, 30)
            .Select(_ => probe.ExecuteAsync(Request("127.0.0.1", "127.0.0.1"), CancellationToken.None).AsTask()));

        Assert.All(responses, r => Assert.Equal(ProbeOutcome.Success, r.Outcome));
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (probe.PendingNativeRequests > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(0, probe.PendingNativeRequests);
    }

    [Fact]
    public async Task AlreadyCancelled_Throws_WithoutSending()
    {
        using var probe = new IcmpProbe(ProbeKind.Gateway);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await probe.ExecuteAsync(Request("127.0.0.1", "127.0.0.1"), cts.Token));
        Assert.Equal(0, probe.PendingNativeRequests);
    }

    [Fact]
    public async Task DisposedProbe_RefusesNewRequests()
    {
        var probe = new IcmpProbe(ProbeKind.Gateway);
        probe.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await probe.ExecuteAsync(Request("127.0.0.1", "127.0.0.1"), CancellationToken.None));
    }

    [Fact]
    public void DnsKind_IsRejected()
    {
        Assert.Throws<ArgumentException>(() => new IcmpProbe(ProbeKind.Dns));
    }
}

/// <summary>Windows IP_STATUS mapping (pure).</summary>
public class IcmpStatusTests
{
    [Fact]
    public void Success_CarriesTheRoundTripTime()
    {
        var response = IcmpStatus.ToResponse(IcmpStatus.Success, 12);

        Assert.Equal(ProbeOutcome.Success, response.Outcome);
        Assert.Equal(TimeSpan.FromMilliseconds(12), response.RoundTripTime);
    }

    [Fact]
    public void SubMillisecondReply_IsZeroMilliseconds_NotATimeout()
    {
        Assert.Equal(ProbeOutcome.Success, IcmpStatus.ToResponse(IcmpStatus.Success, 0).Outcome);
    }

    [Fact]
    public void RequestTimedOut_IsATimeout()
    {
        var response = IcmpStatus.ToResponse(IcmpStatus.RequestTimedOut, 0);

        Assert.Equal(ProbeOutcome.Timeout, response.Outcome);
        Assert.Null(response.RoundTripTime);
    }

    [Theory]
    [InlineData(11002u)]
    [InlineData(11003u)]
    [InlineData(11013u)]
    [InlineData(11040u)]
    public void IcmpErrorsFromTheNetwork_AreUnreachable(uint status)
    {
        Assert.Equal(ProbeOutcome.IcmpUnreachable, IcmpStatus.ToResponse(status, 0).Outcome);
    }

    [Theory]
    [InlineData(11050u)]       // IP_GENERAL_FAILURE
    [InlineData(11012u)]       // IP_BAD_ROUTE
    [InlineData(1231u)]        // ERROR_NETWORK_UNREACHABLE (refused before sending)
    [InlineData(uint.MaxValue)]
    public void LocalFailures_AreLocalErrors_NotLoss(uint status)
    {
        Assert.Equal(ProbeOutcome.LocalError, IcmpStatus.ToResponse(status, 0).Outcome);
    }

    [Fact]
    public void ReplyStructures_AreReadAtTheDocumentedOffsets()
    {
        var v4 = new byte[64];
        BitConverter.GetBytes(11010u).CopyTo(v4, 4);
        BitConverter.GetBytes(7u).CopyTo(v4, 8);
        var v6 = new byte[64];
        BitConverter.GetBytes(0u).CopyTo(v6, 28);
        BitConverter.GetBytes(3u).CopyTo(v6, 32);

        Assert.Equal(new IcmpProbe.IcmpRawResult(11010, 7), IcmpStatus.ParseIPv4Reply(v4));
        Assert.Equal(new IcmpProbe.IcmpRawResult(0, 3), IcmpStatus.ParseIPv6Reply(v6));
    }
}
