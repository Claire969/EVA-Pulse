using System.Buffers.Binary;
using System.Net;
using EvaPulse.Core.Ipv4;
using EvaPulse.Platform.Windows.Ipv4;

namespace EvaPulse.Platform.Windows.Tests;

/// <summary>Phase 6.2: pure parts of the Windows IPv4 reader and the ARP check (synthetic data).</summary>
public sealed class Ipv4PlatformTests
{
    [Theory]
    [InlineData("8.8.8.8,1.1.1.1", 2)]
    [InlineData("8.8.8.8 1.1.1.1", 2)]
    [InlineData("", 0)]
    [InlineData(null, 0)]
    [InlineData("8.8.8.8,not-an-ip", 1)]
    public void Registry_name_server_lists_are_parsed(string? value, int count)
    {
        Assert.Equal(count, WindowsIpv4ConfigurationReader.ParseNameServer(value).Count);
    }

    [Fact]
    public void Gateway_metric_zero_or_empty_means_automatic()
    {
        Assert.Null(WindowsIpv4ConfigurationReader.ParseGatewayMetric(new[] { "0" }));
        Assert.Null(WindowsIpv4ConfigurationReader.ParseGatewayMetric(new[] { string.Empty }));
        Assert.Null(WindowsIpv4ConfigurationReader.ParseGatewayMetric(null));
        Assert.Equal(25, WindowsIpv4ConfigurationReader.ParseGatewayMetric(new[] { "25" }));
        Assert.Equal(5, WindowsIpv4ConfigurationReader.ParseGatewayMetric("5"));
    }

    private static byte[] RouteRow(int index, string destination, byte prefix, string nextHop, int protocol, int origin)
    {
        var row = new byte[104];
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(8), index);
        BinaryPrimitives.WriteUInt16LittleEndian(row.AsSpan(12), 2); // AF_INET
        IPAddress.Parse(destination).GetAddressBytes().CopyTo(row, 16);
        row[40] = prefix;
        BinaryPrimitives.WriteUInt16LittleEndian(row.AsSpan(44), 2);
        IPAddress.Parse(nextHop).GetAddressBytes().CopyTo(row, 48);
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(88), protocol);
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(100), origin);
        return row;
    }

    [Fact]
    public void Route_rows_are_parsed_at_the_documented_offsets()
    {
        var parsed = WindowsIpv4ConfigurationReader.ParseRouteRow(RouteRow(12, "172.20.0.0", 16, "192.168.1.254", 3, 0));

        Assert.NotNull(parsed);
        Assert.Equal(12, parsed.Value.InterfaceIndex);
        Assert.Equal(IPAddress.Parse("172.20.0.0"), parsed.Value.Destination);
        Assert.Equal(16, parsed.Value.PrefixLength);
        Assert.Equal(IPAddress.Parse("192.168.1.254"), parsed.Value.NextHop);
        Assert.True(WindowsIpv4ConfigurationReader.IsCustomRoute(parsed.Value.Protocol, parsed.Value.Origin, parsed.Value.PrefixLength));
    }

    [Fact]
    public void Default_local_and_dhcp_routes_are_not_custom()
    {
        Assert.False(WindowsIpv4ConfigurationReader.IsCustomRoute(3, 0, 0));  // default route
        Assert.False(WindowsIpv4ConfigurationReader.IsCustomRoute(2, 0, 24)); // local subnet route
        Assert.False(WindowsIpv4ConfigurationReader.IsCustomRoute(3, 2, 16)); // DHCP classless route
    }

    [Fact]
    public void Ipv6_or_short_rows_are_ignored()
    {
        var row = RouteRow(1, "10.0.0.0", 8, "0.0.0.0", 3, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(row.AsSpan(12), 23); // AF_INET6

        Assert.Null(WindowsIpv4ConfigurationReader.ParseRouteRow(row));
        Assert.Null(WindowsIpv4ConfigurationReader.ParseRouteRow(new byte[50]));
    }

    [Fact]
    public void Arp_answers_are_interpreted_without_overclaiming()
    {
        var candidate = IPAddress.Parse("192.168.1.50");

        var used = ArpAddressConflictProbe.Interpret(0, [0xAA, 0xBB, 0xCC, 0x01, 0x02, 0x03, 0, 0], 6, candidate);
        Assert.Equal(AddressCheckOutcome.InUse, used.Outcome);
        Assert.Contains("AA-BB-CC-01-02-03", used.Message, StringComparison.Ordinal);

        var silent = ArpAddressConflictProbe.Interpret(67, new byte[8], 0, candidate);
        Assert.Equal(AddressCheckOutcome.NoAnswer, silent.Outcome);
        Assert.Contains("Inconclusive", silent.Message, StringComparison.Ordinal);

        Assert.Equal(AddressCheckOutcome.NotChecked, ArpAddressConflictProbe.Interpret(87, new byte[8], 0, candidate).Outcome);
    }

    [Fact]
    public async Task Missing_helper_reports_unavailable_and_writes_nothing()
    {
        var folder = Path.Combine(Path.GetTempPath(), "evapulse-helper-" + Guid.NewGuid().ToString("N"));
        var writer = new ElevatedIpv4Writer(folder, folder);
        var request = new Ipv4ChangeRequest
        {
            RequestId = Guid.NewGuid(),
            Operation = Ipv4Operation.Apply,
            AdapterId = "{00000000-0000-0000-0000-000000000001}",
            ExpectedFingerprint = "x",
            Target = Ipv4Target.Automatic,
        };

        var result = await writer.ApplyAsync(request, CancellationToken.None);

        Assert.Equal(Ipv4ChangeOutcome.Unavailable, result.Outcome);
        Assert.False(result.MayHaveChanged);
        Assert.False(Directory.Exists(folder));
    }
}

/// <summary>Phase 6.2 rev. 2: registry lease times, VLAN ID, DHCP device name.</summary>
public sealed class Ipv4LiveParsersTests
{
    [Fact]
    public void Lease_times_are_unix_seconds()
    {
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero), WindowsIpv4ConfigurationReader.UnixSeconds(1_795_996_800));
        Assert.Null(WindowsIpv4ConfigurationReader.UnixSeconds(0));
        Assert.Null(WindowsIpv4ConfigurationReader.UnixSeconds("x"));
    }

    [Theory]
    [InlineData("20", 20)]
    [InlineData("0", null)]
    [InlineData("4095", null)]
    [InlineData("abc", null)]
    public void Vlan_ids_are_only_valid_configured_values(string value, int? expected)
    {
        Assert.Equal(expected, WindowsIpv4ConfigurationReader.ParseVlanId(value));
    }

    [Fact]
    public void Dhcp_client_device_name_uses_the_interface_guid()
    {
        Assert.Equal(@"\DEVICE\TCPIP_{11111111-2222-3333-4444-555555555555}", DhcpLeaseNative.DeviceName("{11111111-2222-3333-4444-555555555555}"));
    }
}
