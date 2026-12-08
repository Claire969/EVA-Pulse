using System.Net;
using EvaPulse.Core.Configuration;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Network;

namespace EvaPulse.Core.Tests.Network;

public class NetworkStateMapperTests
{
    private static NetworkAdapterInfo Adapter(bool up = true, AdapterKind kind = AdapterKind.WiFi, bool defaultRoute = false, string id = "{wifi}") =>
        new(id, kind == AdapterKind.WiFi ? "Wi-Fi" : "Ethernet", "Test adapter", kind, up, "AA-BB-CC-DD-EE-FF", 866_000_000, defaultRoute);

    private static IpConfiguration Config(string? ipv4 = "192.168.1.50", string? gateway = "192.168.1.1", params string[] dns) => new()
    {
        IPv4Addresses = ipv4 is null ? [] : [new IpAddressInfo(IPAddress.Parse(ipv4), 24)],
        IPv6Addresses =
        [
            new IpAddressInfo(IPAddress.Parse("fe80::1"), 64),
            new IpAddressInfo(IPAddress.Parse("2001:db8::50"), 64),
        ],
        Gateways = gateway is null ? [] : [IPAddress.Parse(gateway)],
        DnsServers = dns.Select(d => IPAddress.Parse(d)).ToArray(),
        DhcpEnabled = true,
    };

    [Fact]
    public void ConnectedAdapter_GivesSourceGatewayAndDns()
    {
        var state = NetworkStateMapper.ToNetworkState(Adapter(), Config(dns: ["2001:db8::53", "192.168.1.1"]));

        Assert.True(state.IsConnected);
        Assert.Equal(IPAddress.Parse("192.168.1.50"), state.SourceAddress);
        Assert.Equal(IPAddress.Parse("2001:db8::50"), state.SourceAddressV6); // global, not link-local
        Assert.Equal(IPAddress.Parse("192.168.1.1"), state.Gateway);
        Assert.Equal(IPAddress.Parse("192.168.1.1"), state.DnsServers[0]);      // IPv4 DNS first
        Assert.False(state.InterfaceBindingGuaranteed); // Phase 6.4 review: never claimed from a source address
    }

    [Fact]
    public void DownAdapter_OrNoIPv4_IsDisconnected()
    {
        Assert.False(NetworkStateMapper.ToNetworkState(Adapter(up: false), Config()).IsConnected);
        Assert.False(NetworkStateMapper.ToNetworkState(Adapter(), Config(ipv4: null)).IsConnected);
        Assert.False(NetworkStateMapper.ToNetworkState(Adapter(), null).IsConnected);
    }

    [Fact]
    public void SelfAssignedAddress_IsUsedOnlyWhenNothingElseExists()
    {
        var apipa = Config(ipv4: "169.254.10.20", gateway: null);

        var state = NetworkStateMapper.ToNetworkState(Adapter(), apipa);

        Assert.True(apipa.IPv4Addresses[0].IsAutomaticPrivate);
        Assert.Equal(IPAddress.Parse("169.254.10.20"), state.SourceAddress);
        Assert.Null(state.Gateway);
    }

    [Fact]
    public void SubnetMask_IsDerivedFromThePrefix()
    {
        Assert.Equal(IPAddress.Parse("255.255.255.0"), new IpAddressInfo(IPAddress.Parse("10.0.0.1"), 24).SubnetMask);
        Assert.Equal(IPAddress.Parse("255.255.240.0"), new IpAddressInfo(IPAddress.Parse("10.0.0.1"), 20).SubnetMask);
        Assert.Null(new IpAddressInfo(IPAddress.Parse("2001:db8::1"), 64).SubnetMask);
    }

    [Fact]
    public void SameNetwork_DetectsOnlyRelevantChanges()
    {
        var a = NetworkStateMapper.ToNetworkState(Adapter(), Config(dns: ["192.168.1.1"]));
        var b = NetworkStateMapper.ToNetworkState(Adapter(), Config(dns: ["192.168.1.1"]));
        var otherDns = NetworkStateMapper.ToNetworkState(Adapter(), Config(dns: ["8.8.8.8"]));
        var otherGateway = NetworkStateMapper.ToNetworkState(Adapter(), Config(gateway: "192.168.1.254", dns: ["192.168.1.1"]));

        Assert.True(NetworkStateMapper.SameNetwork(a, b));
        Assert.False(NetworkStateMapper.SameNetwork(a, otherDns));
        Assert.False(NetworkStateMapper.SameNetwork(a, otherGateway));
    }

    [Fact]
    public void AutomaticSelection_PrefersTheDefaultRouteAdapter()
    {
        var wifi = Adapter(kind: AdapterKind.WiFi, defaultRoute: true, id: "{wifi}");
        var ethernet = Adapter(kind: AdapterKind.Ethernet, id: "{eth}");
        var down = Adapter(up: false, kind: AdapterKind.Ethernet, defaultRoute: true, id: "{down}");

        Assert.Equal("{wifi}", NetworkStateMapper.ChooseDefault([down, ethernet, wifi])!.Id);
        Assert.Equal("{eth}", NetworkStateMapper.ChooseDefault([down, Adapter(kind: AdapterKind.WiFi, id: "{w2}"), ethernet])!.Id);
        Assert.Null(NetworkStateMapper.ChooseDefault([down]));
    }
}

public class ProbeTargetIPv6Tests
{
    [Fact]
    public void IPv6Target_IsSentFromTheIPv6Source()
    {
        var state = FakeState(withV6: true);
        var settings = new MonitoringSettings { InternetTarget = "2606:4700:4700::1111" };

        var target = ProbeTargetResolver.Resolve(ProbeKind.Internet, state, settings).Target!;

        Assert.Equal(IPAddress.Parse("2001:db8::50"), target.SourceAddress);
        Assert.Equal("2606:4700:4700::1111", target.Target);
    }

    [Fact]
    public void IPv6Target_WithoutIPv6Source_IsIdle_NeverSentFromAnotherAdapter()
    {
        var resolution = ProbeTargetResolver.Resolve(ProbeKind.Internet, FakeState(withV6: false),
            new MonitoringSettings { InternetTarget = "2606:4700:4700::1111" });

        Assert.Null(resolution.Target);
        Assert.Equal(ProbeIdleReason.NoIPv6Address, resolution.Reason);
    }

    [Fact]
    public void HostNameTargets_AreRejected()
    {
        var settings = new MonitoringSettings { InternetTarget = "one.one.one.one" };

        Assert.Contains(settings.Validate(), e => e.Contains("IP address", StringComparison.Ordinal));
        Assert.Equal(ProbeIdleReason.InvalidTarget, ProbeTargetResolver.Resolve(ProbeKind.Internet, FakeState(true), settings).Reason);
    }

    [Fact]
    public void PublicIpLookup_IsDisabledByDefault()
    {
        Assert.False(new MonitoringSettings().PublicIpLookupEnabled);
    }

    [Fact]
    public void Overrides_MustBeIpAddresses()
    {
        var errors = new MonitoringSettings { GatewayTargetOverride = "router.local", DnsServerOverride = "dns.local" }.Validate();

        Assert.Equal(2, errors.Count);
    }

    private static NetworkState FakeState(bool withV6) => new()
    {
        IsConnected = true,
        AdapterId = "wifi-1",
        AdapterName = "Wi-Fi",
        SourceAddress = IPAddress.Parse("192.168.1.50"),
        SourceAddressV6 = withV6 ? IPAddress.Parse("2001:db8::50") : null,
        Gateway = IPAddress.Parse("192.168.1.1"),
        DnsServers = [IPAddress.Parse("192.168.1.1")],
        InterfaceBindingGuaranteed = true,
    };
}

public class WifiFactsTests
{
    [Theory]
    [InlineData(2412.0, WifiBand.Band2_4GHz)]
    [InlineData(5180.0, WifiBand.Band5GHz)]
    [InlineData(5955.0, WifiBand.Band6GHz)]
    public void Band_FromFrequency(double mhz, WifiBand expected)
    {
        Assert.Equal(expected, WifiFacts.BandFromFrequency(mhz));
    }

    [Fact]
    public void Band_FromChannel_IsRefusedWhen6GHzIsPossible()
    {
        Assert.Equal(WifiBand.Band2_4GHz, WifiFacts.BandFromChannel(6, dot11PhyType: 7));  // Wi-Fi 4
        Assert.Equal(WifiBand.Band5GHz, WifiFacts.BandFromChannel(36, dot11PhyType: 8));   // Wi-Fi 5
        Assert.Null(WifiFacts.BandFromChannel(5, dot11PhyType: 10));                        // Wi-Fi 6: 2.4 or 6 GHz?
    }

    [Fact]
    public void Standard_NamesWifi6EOnlyOn6GHz()
    {
        Assert.Equal("Wi-Fi 6 (802.11ax)", WifiFacts.StandardName(10, WifiBand.Band5GHz));
        Assert.Equal("Wi-Fi 6E (802.11ax)", WifiFacts.StandardName(10, WifiBand.Band6GHz));
        Assert.Equal("Wi-Fi 7 (802.11be)", WifiFacts.StandardName(11, null));
        Assert.Null(WifiFacts.StandardName(0, null));
    }

    [Theory]
    [InlineData(100, -50)]
    [InlineData(50, -75)]
    [InlineData(0, -100)]
    public void Rssi_EstimateFromQuality(int quality, int expectedDbm)
    {
        Assert.Equal(expectedDbm, WifiFacts.EstimateRssiFromQuality(quality));
    }

    [Fact]
    public void UnavailableValues_AreNeverMeasurements()
    {
        var info = WifiInfo.Unavailable(WifiStatus.AccessDenied, "Location");

        Assert.False(info.Ssid.HasValue);
        Assert.False(info.RssiDbm.IsGenuineMeasurement);
        Assert.Equal("aa:bb:cc:01:02:03", WifiFacts.FormatBssid([0xAA, 0xBB, 0xCC, 0x01, 0x02, 0x03]));
    }
}
