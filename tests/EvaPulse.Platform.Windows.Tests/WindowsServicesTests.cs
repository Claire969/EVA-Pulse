using System.Buffers.Binary;
using System.Net;
using System.Text;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Models;
using EvaPulse.Platform.Windows.Wlan;

namespace EvaPulse.Platform.Windows.Tests;

/// <summary>WLAN structure parsing from synthetic bytes (pure).</summary>
public class WlanParsersTests
{
    private static readonly byte[] Bssid = [0xAA, 0xBB, 0xCC, 0x01, 0x02, 0x03];

    private static byte[] ConnectionAttributes(int state = 1, string ssid = "EVA-NET", int phy = 10, uint quality = 80, uint rx = 1_201_000, uint tx = 960_000)
    {
        var data = new byte[600];
        BinaryPrimitives.WriteInt32LittleEndian(data, state);
        var ssidBytes = Encoding.UTF8.GetBytes(ssid);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(520), (uint)ssidBytes.Length);
        ssidBytes.CopyTo(data, 524);
        Bssid.CopyTo(data, 560);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(568), phy);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(576), quality);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(580), rx);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(584), tx);
        return data;
    }

    [Fact]
    public void ConnectionAttributes_AreReadAtTheDocumentedOffsets()
    {
        var connection = WlanParsers.ParseConnectionAttributes(ConnectionAttributes())!;

        Assert.True(connection.IsConnected);
        Assert.Equal("EVA-NET", connection.Ssid);
        Assert.Equal(Bssid, connection.Bssid);
        Assert.Equal(10, connection.PhyType);
        Assert.Equal(80, connection.SignalQuality);
        Assert.Equal(1_201_000u, connection.RxRateKbps);
        Assert.Equal(960_000u, connection.TxRateKbps);
    }

    [Fact]
    public void TooShortBuffer_IsRejected()
    {
        Assert.Null(WlanParsers.ParseConnectionAttributes(new byte[100]));
    }

    [Fact]
    public void DisconnectedState_IsReported()
    {
        Assert.False(WlanParsers.ParseConnectionAttributes(ConnectionAttributes(state: 4))!.IsConnected);
    }

    [Fact]
    public void BssList_GivesTheConnectedAccessPointFrequency()
    {
        var list = new byte[WlanParsers.BssListHeaderSize + (2 * WlanParsers.BssEntrySize)];
        BinaryPrimitives.WriteUInt32LittleEndian(list, (uint)list.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(list.AsSpan(4), 2);
        var first = WlanParsers.BssListHeaderSize;
        var second = first + WlanParsers.BssEntrySize;
        new byte[] { 1, 2, 3, 4, 5, 6 }.CopyTo(list, first + 40);
        BinaryPrimitives.WriteUInt32LittleEndian(list.AsSpan(first + 92), 2_412_000);
        Bssid.CopyTo(list, second + 40);
        BinaryPrimitives.WriteUInt32LittleEndian(list.AsSpan(second + 92), 5_955_000);

        Assert.Equal(5_955_000u, WlanParsers.FindCenterFrequencyKHz(list, Bssid));
        Assert.Null(WlanParsers.FindCenterFrequencyKHz(list, new byte[] { 9, 9, 9, 9, 9, 9 }));
    }
}

/// <summary>Real Windows services: they must never throw for "no information" and never change anything.</summary>
public class WindowsReadOnlyServicesTests
{
    [Fact]
    public void Adapters_AreListed_WithoutLoopback()
    {
        var adapters = new WindowsNetworkAdapterService().GetAdapters();

        Assert.All(adapters, a => Assert.False(string.IsNullOrWhiteSpace(a.Id)));
        Assert.DoesNotContain(adapters, a => a.Description.Contains("Loopback Pseudo-Interface", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void IpConfiguration_OfAnUnknownAdapter_IsNull()
    {
        Assert.Null(new WindowsNetworkAdapterService().GetIpConfiguration("{00000000-0000-0000-0000-000000000000}"));
    }

    [Fact]
    public void IpConfiguration_OfEveryAdapter_CanBeReadWithoutException()
    {
        var service = new WindowsNetworkAdapterService();
        foreach (var adapter in service.GetAdapters())
        {
            var configuration = service.GetIpConfiguration(adapter.Id);
            if (configuration is not null)
            {
                Assert.All(configuration.IPv4Addresses, a => Assert.InRange(a.PrefixLength, 0, 32));
            }
        }
    }

    [Fact]
    public void Wifi_OfANonWirelessId_IsUnavailable_NotAnException()
    {
        using var wlan = new WindowsWirelessInformationService();

        Assert.Equal(WifiStatus.NotWireless, wlan.GetWifiInfo("not-a-guid").Status);
        var unknown = wlan.GetWifiInfo(Guid.NewGuid().ToString("B"));
        Assert.NotEqual(WifiStatus.Connected, unknown.Status);
        Assert.False(unknown.Ssid.HasValue);
    }

    [Fact]
    public void PowerNotifications_RegisterAndUnregister_WithoutAdminRights()
    {
        var power = new WindowsPowerEventSource();
        power.Dispose();
        power.Dispose(); // idempotent
    }
}

/// <summary>Network state source with a fake adapter service (deterministic).</summary>
public class WindowsNetworkStateSourceTests
{
    private sealed class FakeAdapters : INetworkAdapterService
    {
        public string Gateway { get; set; } = "192.168.1.1";

        public bool Up { get; set; } = true;

        public IReadOnlyList<NetworkAdapterInfo> GetAdapters() =>
            [new NetworkAdapterInfo("{wifi}", "Wi-Fi", "Test", AdapterKind.WiFi, Up, null, null, true)];

        public IpConfiguration? GetIpConfiguration(string adapterId) => new()
        {
            IPv4Addresses = [new IpAddressInfo(IPAddress.Parse("192.168.1.50"), 24)],
            Gateways = [IPAddress.Parse(Gateway)],
            DnsServers = [IPAddress.Parse("192.168.1.1")],
        };
    }

    [Fact]
    public void Refresh_RaisesOnlyWhenSomethingRelevantChanged()
    {
        var adapters = new FakeAdapters();
        using var source = new WindowsNetworkStateSource(adapters, "{wifi}");
        var raised = new List<NetworkState>();
        source.StateChanged += (_, s) => raised.Add(s);

        source.Refresh();
        Assert.Empty(raised);

        adapters.Gateway = "192.168.1.254";
        source.Refresh();
        Assert.Single(raised);
        Assert.Equal(IPAddress.Parse("192.168.1.254"), source.Current.Gateway);

        adapters.Up = false;
        source.Refresh();
        Assert.Equal(2, raised.Count);
        Assert.False(source.Current.IsConnected);
    }

    [Fact]
    public void UnknownAdapter_IsDisconnected()
    {
        using var source = new WindowsNetworkStateSource(new FakeAdapters(), "{missing}");

        Assert.False(source.Current.IsConnected);
        Assert.Equal("Adapter not found", source.Current.AdapterName);
    }

    [Fact]
    public void SelectAdapter_SwitchesAndNotifies()
    {
        using var source = new WindowsNetworkStateSource(new FakeAdapters(), "{missing}");
        var raised = 0;
        source.StateChanged += (_, _) => raised++;

        source.SelectAdapter("{wifi}");

        Assert.Equal(1, raised);
        Assert.True(source.Current.IsConnected);
        Assert.Equal("{wifi}", source.AdapterId);
    }
}

/// <summary>Public IP lookup with a fake HTTP handler and clock (no network).</summary>
public class PublicIpServiceTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 26, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond());
        }
    }

    private static (PublicIpService Service, FakeHandler Handler, ManualTime Time) Create(Func<HttpResponseMessage> respond)
    {
        var handler = new FakeHandler(respond);
        var time = new ManualTime();
        return (new PublicIpService(new Uri("https://example.test/"), _ => handler, time), handler, time);
    }

    private static HttpResponseMessage Text(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body) };

    [Fact]
    public async Task ValidAnswer_IsAMeasuredAddress_WithItsBindingNote()
    {
        var (service, _, _) = Create(() => Text("203.0.113.7\n"));

        var result = await service.LookupAsync(IPAddress.Parse("192.168.1.50"), CancellationToken.None);

        Assert.True(result.Address.IsGenuineMeasurement);
        Assert.Equal(IPAddress.Parse("203.0.113.7"), result.Address.Value);
        Assert.Contains("bound to 192.168.1.50", result.Note);
        Assert.False(result.FromCache);
    }

    [Fact]
    public async Task Results_AreCached_NoContinuousPolling()
    {
        var (service, handler, time) = Create(() => Text("203.0.113.7"));
        var source = IPAddress.Parse("192.168.1.50");

        await service.LookupAsync(source, CancellationToken.None);
        time.Now += TimeSpan.FromMinutes(2);
        var cached = await service.LookupAsync(source, CancellationToken.None);
        time.Now += TimeSpan.FromMinutes(4);
        await service.LookupAsync(source, CancellationToken.None);

        Assert.True(cached.FromCache);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task Failures_AreUnavailable_AndNotRetriedImmediately()
    {
        var (service, handler, time) = Create(() => Text("error", HttpStatusCode.InternalServerError));

        var first = await service.LookupAsync(null, CancellationToken.None);
        time.Now += TimeSpan.FromSeconds(5);
        var second = await service.LookupAsync(null, CancellationToken.None);

        Assert.False(first.Address.HasValue);
        Assert.False(second.Address.HasValue);
        Assert.Equal(1, handler.Calls);
        Assert.Contains("Not bound to an adapter", first.Note);
    }

    [Fact]
    public async Task UnexpectedContent_IsNeverPresentedAsAnAddress()
    {
        var (service, _, _) = Create(() => Text("<html>Hello</html>"));

        var result = await service.LookupAsync(null, CancellationToken.None);

        Assert.False(result.Address.HasValue);
    }
}

/// <summary>Adapter list filtering (Phase 4 field review: 85 entries including NDIS filters).</summary>
public class AdapterFilterTests
{
    [Theory]
    [InlineData(System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211, true, true, true)]
    [InlineData(System.Net.NetworkInformation.NetworkInterfaceType.Ethernet, true, false, true)]
    [InlineData(System.Net.NetworkInformation.NetworkInterfaceType.Ethernet, false, true, true)]   // IPv6-only VPN / virtual adapter stays
    [InlineData(System.Net.NetworkInformation.NetworkInterfaceType.Ethernet, false, false, false)] // NDIS filter pseudo-interface
    [InlineData(System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211, false, false, false)]
    [InlineData(System.Net.NetworkInformation.NetworkInterfaceType.Loopback, true, true, false)]
    [InlineData(System.Net.NetworkInformation.NetworkInterfaceType.Tunnel, true, true, false)]
    public void DefaultView_ShowsOnlyIpCapableAdapters(System.Net.NetworkInformation.NetworkInterfaceType type, bool ipv4, bool ipv6, bool selectable)
    {
        Assert.Equal(selectable, WindowsNetworkAdapterService.IsSelectable(type, ipv4, ipv6));
    }

    [Fact]
    public void AdvancedView_ContainsAtLeastTheDefaultView()
    {
        var service = new WindowsNetworkAdapterService();

        var visible = service.GetAdapters().Select(a => a.Id).ToHashSet();
        var all = service.GetAllAdapters().Select(a => a.Id).ToHashSet();

        Assert.Subset(all, visible);
    }
}
