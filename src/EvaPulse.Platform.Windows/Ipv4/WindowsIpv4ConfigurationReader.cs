using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;
using EvaPulse.Platform.Windows.Native;
using Microsoft.Win32;

namespace EvaPulse.Platform.Windows.Ipv4;

/// <summary>
/// Reads everything an IPv4 change could affect, without administrator rights:
/// <list type="bullet">
/// <item>addresses, gateways, DNS in use, DHCP flag and server: .NET NetworkInterface (IP Helper);</item>
/// <item>manual DNS servers and manual gateway metric: the interface's TCP/IP parameters in the registry (read-only);</item>
/// <item>custom static routes: GetIpForwardTable2 (read-only).</item>
/// </list>
/// The interface is found by its GUID; the index is reported but never used as identity.
/// </summary>
public sealed class WindowsIpv4ConfigurationReader : IIpv4ConfigurationReader
{
    private const string InterfacesKey = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\";
    private const string NetClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
    private readonly Dictionary<string, AdapterDriverInfo?> _drivers = new(StringComparer.OrdinalIgnoreCase);
    private const int RouteRowSize = 104;
    private const int RouteTableOffset = 8;
    private const int ProtocolNetworkManagement = 3;
    private const int OriginManual = 0;

    public Ipv4Snapshot? Read(string adapterId)
    {
        if (string.IsNullOrWhiteSpace(adapterId))
        {
            return null;
        }

        NetworkInterface? nic;
        try
        {
            nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => string.Equals(n.Id, adapterId, StringComparison.OrdinalIgnoreCase));
        }
        catch (NetworkInformationException)
        {
            return null;
        }

        if (nic is null)
        {
            return null;
        }

        IPInterfaceProperties properties;
        IPv4InterfaceProperties? v4 = null;
        try
        {
            properties = nic.GetIPProperties();
            v4 = properties.GetIPv4Properties();
        }
        catch (NetworkInformationException)
        {
            return new Ipv4Snapshot { AdapterId = nic.Id, AdapterName = nic.Name, AdapterDescription = nic.Description, RoutesKnown = false };
        }

        var registry = ReadRegistry(nic.Id);
        var addressMode = v4 is null ? Ipv4Mode.Unknown : v4.IsDhcpEnabled ? Ipv4Mode.Automatic : Ipv4Mode.Static;
        var dnsMode = registry is null
            ? (addressMode == Ipv4Mode.Static ? Ipv4Mode.Static : Ipv4Mode.Unknown)
            : registry.Value.StaticDns.Count > 0 || addressMode == Ipv4Mode.Static ? Ipv4Mode.Static : Ipv4Mode.Automatic;

        var addresses = properties.UnicastAddresses
            .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(u => new IpAddressInfo(u.Address, u.PrefixLength)).ToArray();
        var routes = v4 is null ? null : CustomRoutes(v4.Index);

        return new Ipv4Snapshot
        {
            AdapterId = nic.Id,
            AdapterName = nic.Name,
            AdapterDescription = nic.Description,
            InterfaceIndex = v4?.Index,
            IsUp = nic.OperationalStatus == OperationalStatus.Up,
            AddressMode = addressMode,
            DnsMode = dnsMode,
            Addresses = addresses,
            Gateways = properties.GatewayAddresses.Select(g => g.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any)).ToArray(),
            GatewayMetric = registry?.GatewayMetric,
            DnsServers = properties.DnsAddresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToArray(),
            StaticDnsServers = registry?.StaticDns ?? [],
            DhcpServer = DhcpServer(properties),
            CustomRoutes = routes ?? [],
            RoutesKnown = routes is not null,
            IPv6Addresses = properties.UnicastAddresses
                .Where(u => u.Address.AddressFamily == AddressFamily.InterNetworkV6)
                .Select(u => new IpAddressInfo(u.Address, u.PrefixLength)).ToArray(),
            RecordedLease = registry?.Lease,
            MacAddress = Mac(nic),
            LinkSpeedBitsPerSecond = Speed(nic),
            Driver = DriverOf(nic.Id),
        };
    }

    /// <summary>LeaseObtainedTime / LeaseTerminatesTime: seconds since 1970-01-01 UTC (DWORD). Pure, unit-tested.</summary>
    internal static DateTimeOffset? UnixSeconds(object? value) => value switch
    {
        int i when i > 0 => DateTimeOffset.FromUnixTimeSeconds((uint)i),
        long l when l > 0 => DateTimeOffset.FromUnixTimeSeconds(l),
        _ => null,
    };

    /// <summary>VLAN ID from the driver's advanced properties ("VlanID" / "*VlanID"), 1–4094 only. Pure, unit-tested.</summary>
    internal static int? ParseVlanId(object? value)
    {
        int? id = value switch
        {
            string text when int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) => parsed,
            int number => number,
            _ => null,
        };
        return id is >= 1 and <= 4094 ? id : null;
    }

    /// <summary>Driver details and configured VLAN ID, read once per interface (driver changes need a restart of EVA Pulse).</summary>
    private AdapterDriverInfo? DriverOf(string adapterId)
    {
        lock (_drivers)
        {
            if (_drivers.TryGetValue(adapterId, out var cached))
            {
                return cached;
            }
        }

        AdapterDriverInfo? info = null;
        try
        {
            using var classKey = Registry.LocalMachine.OpenSubKey(NetClassKey, writable: false);
            foreach (var name in classKey?.GetSubKeyNames() ?? [])
            {
                if (name.Length != 4 || !name.All(char.IsAsciiDigit))
                {
                    continue;
                }

                using var key = classKey!.OpenSubKey(name, writable: false);
                if (key?.GetValue("NetCfgInstanceId") is string id && string.Equals(id, adapterId, StringComparison.OrdinalIgnoreCase))
                {
                    info = new AdapterDriverInfo(
                        key.GetValue("ProviderName") as string,
                        key.GetValue("DriverVersion") as string,
                        key.GetValue("DriverDate") as string,
                        ParseVlanId(key.GetValue("VlanID")) ?? ParseVlanId(key.GetValue("*VlanID")));
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            info = null;
        }

        lock (_drivers)
        {
            _drivers[adapterId] = info;
        }

        return info;
    }

    private static string? Mac(NetworkInterface nic)
    {
        try
        {
            var bytes = nic.GetPhysicalAddress().GetAddressBytes();
            return bytes.Length == 0 ? null : string.Join('-', bytes.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    private static long? Speed(NetworkInterface nic)
    {
        try
        {
            return nic.Speed > 0 ? nic.Speed : null;
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    /// <summary>"8.8.8.8,1.1.1.1" or "8.8.8.8 1.1.1.1" (registry NameServer). Pure, unit-tested.</summary>
    internal static IReadOnlyList<IPAddress> ParseNameServer(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(t => Ipv4Math.TryParseAddress(t, out var a) ? a : null)
                .OfType<IPAddress>().ToArray();

    /// <summary>DefaultGatewayMetric (REG_MULTI_SZ): "0" or empty means automatic. Pure, unit-tested.</summary>
    internal static int? ParseGatewayMetric(object? value)
    {
        var text = value switch
        {
            string[] list => list.FirstOrDefault(),
            string single => single,
            _ => null,
        };
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var metric) && metric > 0 ? metric : null;
    }

    /// <summary>
    /// Parses one MIB_IPFORWARD_ROW2 (104 bytes, x64/x86 layout): interface index at 8, destination SOCKADDR_INET
    /// at 12 (IPv4 address at +4), prefix length at 40, next hop at 44 (+4), protocol at 88, origin at 100. Pure.
    /// </summary>
    internal static (int InterfaceIndex, IPAddress Destination, int PrefixLength, IPAddress NextHop, int Protocol, int Origin)? ParseRouteRow(ReadOnlySpan<byte> row)
    {
        if (row.Length < RouteRowSize || BinaryPrimitives.ReadUInt16LittleEndian(row[12..]) != NativeMethods.AfInet)
        {
            return null;
        }

        return (
            BinaryPrimitives.ReadInt32LittleEndian(row[8..]),
            new IPAddress(row.Slice(16, 4)),
            row[40],
            new IPAddress(row.Slice(48, 4)),
            BinaryPrimitives.ReadInt32LittleEndian(row[88..]),
            BinaryPrimitives.ReadInt32LittleEndian(row[100..]));
    }

    /// <summary>Custom routes = manual static routes ("network management", manual origin) with a prefix, i.e. not the default route.</summary>
    internal static bool IsCustomRoute(int protocol, int origin, int prefixLength) =>
        protocol == ProtocolNetworkManagement && origin == OriginManual && prefixLength > 0;

    private static IReadOnlyList<Ipv4Route>? CustomRoutes(int interfaceIndex)
    {
        IntPtr table = IntPtr.Zero;
        try
        {
            if (NativeMethods.GetIpForwardTable2(NativeMethods.AfInet, out table) != NativeMethods.ErrorSuccess || table == IntPtr.Zero)
            {
                return null;
            }

            var count = Marshal.ReadInt32(table);
            var routes = new List<Ipv4Route>();
            var buffer = new byte[RouteRowSize];
            for (var i = 0; i < count; i++)
            {
                Marshal.Copy(IntPtr.Add(table, RouteTableOffset + (i * RouteRowSize)), buffer, 0, RouteRowSize);
                if (ParseRouteRow(buffer) is { } row && row.InterfaceIndex == interfaceIndex && IsCustomRoute(row.Protocol, row.Origin, row.PrefixLength))
                {
                    routes.Add(new Ipv4Route(row.Destination, row.PrefixLength, row.NextHop));
                }
            }

            return routes;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            if (table != IntPtr.Zero)
            {
                NativeMethods.FreeMibTable(table);
            }
        }
    }

    private static (IReadOnlyList<IPAddress> StaticDns, int? GatewayMetric, DhcpLease? Lease)? ReadRegistry(string adapterId)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(InterfacesKey + adapterId, writable: false);
            if (key is null)
            {
                return null;
            }

            DhcpLease? lease = null;
            if (Ipv4Math.TryParseAddress(key.GetValue("DhcpIPAddress") as string, out var leased) && !leased.Equals(IPAddress.Any)
                && Ipv4Math.TryParsePrefix(key.GetValue("DhcpSubnetMask") as string, out var prefix))
            {
                var gateway = key.GetValue("DhcpDefaultGateway") is string[] gateways && gateways.Length > 0
                              && Ipv4Math.TryParseAddress(gateways[0], out var g) ? g : null;
                lease = new DhcpLease(
                    leased,
                    prefix,
                    gateway,
                    ParseNameServer(key.GetValue("DhcpNameServer") as string),
                    Ipv4Math.TryParseAddress(key.GetValue("DhcpServer") as string, out var server) ? server : null,
                    UnixSeconds(key.GetValue("LeaseObtainedTime")),
                    UnixSeconds(key.GetValue("LeaseTerminatesTime")));
            }

            return (ParseNameServer(key.GetValue("NameServer") as string), ParseGatewayMetric(key.GetValue("DefaultGatewayMetric")), lease);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return null;
        }
    }

    private static IPAddress? DhcpServer(IPInterfaceProperties properties)
    {
        try
        {
            return properties.DhcpServerAddresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            return null;
        }
    }
}
