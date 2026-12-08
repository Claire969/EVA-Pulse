using System.Net;
using EvaPulse.Core.Pulse;

namespace EvaPulse.Platform.Windows.Tests;

/// <summary>
/// Phase 6.4 — route verification building blocks. The real dual-adapter egress check (packet capture on both
/// interfaces) is manual: WINDOWS_VALIDATION.md §30.
/// </summary>
public class RouteVerificationTests
{
    [Fact]
    public void SockaddrInet_for_ipv4_is_family_port_then_the_address()
    {
        var buffer = WindowsRouteVerifier.SockaddrInet(IPAddress.Parse("192.168.1.20"));

        Assert.Equal(28, buffer.Length);
        Assert.Equal(2, BitConverter.ToUInt16(buffer, 0));     // AF_INET
        Assert.Equal(0, BitConverter.ToUInt16(buffer, 2));     // port
        Assert.Equal(new byte[] { 192, 168, 1, 20 }, buffer[4..8]);
    }

    [Fact]
    public void SockaddrInet_for_ipv6_carries_the_address_and_its_scope()
    {
        var address = IPAddress.Parse("fe80::1%7");

        var buffer = WindowsRouteVerifier.SockaddrInet(address);

        Assert.Equal(23, BitConverter.ToUInt16(buffer, 0));    // AF_INET6
        Assert.Equal(address.GetAddressBytes(), buffer[8..24]);
        Assert.Equal(7u, BitConverter.ToUInt32(buffer, 24));
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("{7a1d5b0e-0000-4000-8000-0000000000ff}")] // no such interface
    public void An_unknown_interface_is_unavailable_never_verified(string adapterId)
    {
        var check = new WindowsRouteVerifier().Check(adapterId, IPAddress.Parse("10.0.0.2"), IPAddress.Parse("1.1.1.1"));

        Assert.Equal(RouteVerdict.Unavailable, check.Verdict);
        Assert.False(string.IsNullOrWhiteSpace(check.Detail));
    }

    [Fact]
    public void A_missing_source_address_is_unavailable()
    {
        var loopback = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .FirstOrDefault(n => n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback);
        if (loopback is null)
        {
            return; // no loopback interface reported on this machine: nothing to check
        }

        var check = new WindowsRouteVerifier().Check(loopback.Id, null, IPAddress.Loopback);

        Assert.Equal(RouteVerdict.Unavailable, check.Verdict);
    }
}
