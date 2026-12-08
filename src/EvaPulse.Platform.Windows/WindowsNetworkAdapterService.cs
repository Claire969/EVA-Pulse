using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Models;
using EvaPulse.Platform.Windows.Native;

namespace EvaPulse.Platform.Windows;

/// <summary>
/// Lists adapters and reads their IP configuration through .NET's NetworkInterface API
/// (backed by Windows IP Helper). Read-only.
/// </summary>
public sealed class WindowsNetworkAdapterService : INetworkAdapterService
{
    private static readonly IPAddress InternetProbeAddress = IPAddress.Parse("1.1.1.1");

    /// <summary>
    /// Adapters that can carry IP traffic. NDIS filter pseudo-interfaces ("…-WFP Native MAC Layer
    /// LightWeight Filter-0000", "…-QoS Packet Scheduler-0000"…) do not support IPv4 or IPv6 and are hidden.
    /// VPN and virtual adapters that carry IP stay visible.
    /// </summary>
    public IReadOnlyList<NetworkAdapterInfo> GetAdapters() => ListAdapters(includeAll: false);

    /// <summary>Advanced view: every interface Windows reports, except loopback.</summary>
    public IReadOnlyList<NetworkAdapterInfo> GetAllAdapters() => ListAdapters(includeAll: true);

    /// <summary>Default-view rule: not loopback/tunnel, and supports IPv4 or IPv6. Pure, unit-tested.</summary>
    internal static bool IsSelectable(NetworkInterfaceType type, bool supportsIPv4, bool supportsIPv6) =>
        type is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) && (supportsIPv4 || supportsIPv6);

    private static IReadOnlyList<NetworkAdapterInfo> ListAdapters(bool includeAll)
    {
        var defaultRouteIndex = DefaultRouteInterfaceIndex();
        var adapters = new List<NetworkAdapterInfo>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            if (!includeAll && !IsSelectable(nic.NetworkInterfaceType, Supports(nic, NetworkInterfaceComponent.IPv4), Supports(nic, NetworkInterfaceComponent.IPv6)))
            {
                continue;
            }

            adapters.Add(new NetworkAdapterInfo(
                nic.Id,
                nic.Name,
                nic.Description,
                KindOf(nic.NetworkInterfaceType),
                nic.OperationalStatus == OperationalStatus.Up,
                FormatMac(nic),
                LinkSpeed(nic),
                defaultRouteIndex is { } index && IPv4Index(nic) == index));
        }

        return adapters;
    }

    public IpConfiguration? GetIpConfiguration(string adapterId)
    {
        var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Id == adapterId);
        if (nic is null)
        {
            return null;
        }

        IPInterfaceProperties properties;
        try
        {
            properties = nic.GetIPProperties();
        }
        catch (NetworkInformationException)
        {
            return null;
        }

        var unicast = properties.UnicastAddresses;
        return new IpConfiguration
        {
            IPv4Addresses = unicast
                .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(u => new IpAddressInfo(u.Address, u.PrefixLength))
                .ToArray(),
            IPv6Addresses = unicast
                .Where(u => u.Address.AddressFamily == AddressFamily.InterNetworkV6)
                .Select(u => new IpAddressInfo(u.Address, u.PrefixLength))
                .ToArray(),
            Gateways = properties.GatewayAddresses.Select(g => g.Address).ToArray(),
            DnsServers = properties.DnsAddresses.ToArray(),
            DhcpEnabled = DhcpEnabled(nic),
            DhcpServers = DhcpServers(properties),
        };
    }

    private static bool Supports(NetworkInterface nic, NetworkInterfaceComponent component)
    {
        try
        {
            return nic.Supports(component);
        }
        catch (NetworkInformationException)
        {
            return false;
        }
    }

    internal static AdapterKind KindOf(NetworkInterfaceType type) => type switch
    {
        NetworkInterfaceType.Wireless80211 => AdapterKind.WiFi,
        NetworkInterfaceType.Ethernet
            or NetworkInterfaceType.GigabitEthernet
            or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.FastEthernetFx
            or NetworkInterfaceType.Ethernet3Megabit => AdapterKind.Ethernet,
        NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp => AdapterKind.Tunnel, // Windows' own interface type
        _ => AdapterKind.Other,
    };

    private static string? FormatMac(NetworkInterface nic)
    {
        try
        {
            var bytes = nic.GetPhysicalAddress().GetAddressBytes();
            return bytes.Length == 0 ? null : string.Join('-', bytes.Select(b => b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    private static long? LinkSpeed(NetworkInterface nic)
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

    private static int? IPv4Index(NetworkInterface nic)
    {
        try
        {
            return nic.GetIPProperties().GetIPv4Properties()?.Index;
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    private static bool? DhcpEnabled(NetworkInterface nic)
    {
        try
        {
            return nic.GetIPProperties().GetIPv4Properties()?.IsDhcpEnabled;
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    private static IReadOnlyList<IPAddress> DhcpServers(IPInterfaceProperties properties)
    {
        try
        {
            return properties.DhcpServerAddresses.ToArray();
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            return [];
        }
    }

    /// <summary>Interface Windows uses to reach the Internet probe address (read-only route lookup).</summary>
    private static int? DefaultRouteInterfaceIndex()
    {
        var destination = BitConverter.ToUInt32(InternetProbeAddress.GetAddressBytes(), 0);
        return NativeMethods.GetBestInterface(destination, out var index) == NativeMethods.ErrorSuccess ? (int)index : null;
    }
}
