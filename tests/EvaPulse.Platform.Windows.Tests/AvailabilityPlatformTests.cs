using System.Net;
using System.Net.Sockets;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Pulse;
using EvaPulse.Platform.Windows;
using EvaPulse.Platform.Windows.Ipv4;

namespace EvaPulse.Platform.Windows.Tests;

/// <summary>r5.4.4: classification of the overlay's ARP and TCP answers (pure parts; synthetic documentation addresses).</summary>
public sealed class AvailabilityPlatformTests
{
    private static readonly IPAddress Candidate = IPAddress.Parse("192.0.2.80");

    [Fact]
    public void A_fresh_arp_reply_stays_evidence()
    {
        var reply = new AddressCheck(AddressCheckOutcome.InUse, "answered");
        Assert.Equal(AddressCheckOutcome.InUse, ArpAddressConflictProbe.Qualify(reply, "AA-BB-CC-00-00-01", null, "AA-BB-CC-00-00-FE", Candidate).Outcome);
    }

    [Fact]
    public void The_gateway_mac_or_a_cached_entry_is_ambiguous()
    {
        var reply = new AddressCheck(AddressCheckOutcome.InUse, "answered");
        var proxy = ArpAddressConflictProbe.Qualify(reply, "AA-BB-CC-00-00-FE", null, "aa-bb-cc-00-00-fe", Candidate);
        Assert.Equal(AddressCheckOutcome.Ambiguous, proxy.Outcome);
        Assert.Contains("proxy ARP", proxy.Message, StringComparison.Ordinal);

        var cached = ArpAddressConflictProbe.Qualify(reply, "AA-BB-CC-00-00-01", "AA-BB-CC-00-00-01", null, Candidate);
        Assert.Equal(AddressCheckOutcome.Ambiguous, cached.Outcome);
        Assert.Contains("neighbour cache", cached.Message, StringComparison.Ordinal);

        var silent = new AddressCheck(AddressCheckOutcome.NoAnswer, "none");
        Assert.Same(silent, ArpAddressConflictProbe.Qualify(silent, string.Empty, "AA", "BB", Candidate)); // only replies are qualified
    }

    [Theory]
    [InlineData(SocketError.ConnectionRefused, TcpReachability.Refused)]
    [InlineData(SocketError.ConnectionReset, TcpReachability.Refused)]
    [InlineData(SocketError.TimedOut, TcpReachability.TimedOut)]
    [InlineData(SocketError.HostUnreachable, TcpReachability.Unreachable)]
    [InlineData(SocketError.NetworkUnreachable, TcpReachability.Unreachable)]
    [InlineData(SocketError.AddressNotAvailable, TcpReachability.Unavailable)]
    [InlineData(SocketError.AccessDenied, TcpReachability.Unavailable)]
    [InlineData(SocketError.NoBufferSpaceAvailable, TcpReachability.Error)]
    public void Socket_errors_are_classified_without_overclaiming(SocketError error, TcpReachability expected) =>
        Assert.Equal(expected, TcpReachabilityProbe.Classify(error));

    [Fact]
    public async Task A_non_ipv4_request_is_not_attempted()
    {
        var probe = new TcpReachabilityProbe();
        var result = await probe.ConnectAsync(new TcpReachabilityRequest("{X}", null, IPAddress.IPv6Loopback, Candidate, 80, TimeSpan.FromSeconds(1)), CancellationToken.None);
        Assert.Equal(TcpReachability.Unavailable, result);
    }
}

/// <summary>6.5-m2: TTL-limited echo statuses and the route's next hop (pure parts; synthetic addresses).</summary>
public sealed class DiscoveryPlatformTests
{
    private static uint Native(string address) => BitConverter.ToUInt32(IPAddress.Parse(address).GetAddressBytes(), 0);

    [Fact]
    public void Ttl_statuses_are_discovery_evidence_not_measurements()
    {
        var exceeded = IcmpStatus.ToHop(11013, Native("198.51.100.1"));
        Assert.Equal(HopStatus.TimeExceeded, exceeded.Status);
        Assert.Equal(IPAddress.Parse("198.51.100.1"), exceeded.From);
        Assert.Equal(HopStatus.EchoReply, IcmpStatus.ToHop(0, Native("1.1.1.1")).Status);
        Assert.Equal(HopStatus.NoReply, IcmpStatus.ToHop(11010, 0).Status);
        Assert.Equal(HopStatus.Unreachable, IcmpStatus.ToHop(11003, Native("198.51.100.1")).Status);
        Assert.Equal(HopStatus.LocalError, IcmpStatus.ToHop(11050, 0).Status);
    }

    [Fact]
    public void The_route_next_hop_is_read_from_sockaddr_inet()
    {
        var sockaddr = WindowsRouteVerifier.SockaddrInet(IPAddress.Parse("192.168.77.254"));
        Assert.Equal(IPAddress.Parse("192.168.77.254"), WindowsRouteVerifier.NextHopOf(sockaddr));
        Assert.Null(WindowsRouteVerifier.NextHopOf(WindowsRouteVerifier.SockaddrInet(IPAddress.Any))); // on-link
        Assert.Null(WindowsRouteVerifier.NextHopOf(WindowsRouteVerifier.SockaddrInet(IPAddress.IPv6Loopback)));
    }
}
