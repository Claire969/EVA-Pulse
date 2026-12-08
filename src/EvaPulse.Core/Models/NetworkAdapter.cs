using System.Net;
using System.Net.Sockets;

namespace EvaPulse.Core.Models;

/// <summary>Physical kind of a network adapter.</summary>
public enum AdapterKind
{
    Ethernet,
    WiFi,
    Other,

    /// <summary>Phase 6.2.2-a3: Windows reports a tunnel or PPP interface (VPN, IP tunnel). Never inferred from a name.</summary>
    Tunnel,
}

/// <summary>A network adapter as listed for selection. Platform-neutral data.</summary>
/// <param name="Id">Stable identifier (Windows interface GUID, "{...}").</param>
/// <param name="Name">Name shown by Windows, e.g. "Wi-Fi".</param>
/// <param name="Description">Driver description, e.g. "Intel(R) Wi-Fi 6E AX211 160MHz".</param>
/// <param name="Kind">Ethernet, Wi-Fi or other.</param>
/// <param name="IsUp">Operational status is Up.</param>
/// <param name="MacAddress">Physical address "AA-BB-CC-DD-EE-FF", when available.</param>
/// <param name="LinkSpeedBitsPerSecond">Negotiated link speed reported by Windows, when available.</param>
/// <param name="IsDefaultRouteInterface">Windows currently routes Internet traffic through this adapter.</param>
public sealed record NetworkAdapterInfo(
    string Id,
    string Name,
    string Description,
    AdapterKind Kind,
    bool IsUp,
    string? MacAddress,
    long? LinkSpeedBitsPerSecond,
    bool IsDefaultRouteInterface);

/// <summary>An IP address with its prefix length.</summary>
public sealed record IpAddressInfo(IPAddress Address, int PrefixLength)
{
    /// <summary>IPv4 subnet mask (e.g. 255.255.255.0); null for IPv6.</summary>
    public IPAddress? SubnetMask
    {
        get
        {
            if (Address.AddressFamily != AddressFamily.InterNetwork || PrefixLength is < 0 or > 32)
            {
                return null;
            }

            var mask = PrefixLength == 0 ? 0u : uint.MaxValue << (32 - PrefixLength);
            return new IPAddress(new byte[] { (byte)(mask >> 24), (byte)(mask >> 16), (byte)(mask >> 8), (byte)mask });
        }
    }

    /// <summary>169.254.0.0/16: Windows self-assigned this address because DHCP did not answer.</summary>
    public bool IsAutomaticPrivate =>
        Address.AddressFamily == AddressFamily.InterNetwork && Address.GetAddressBytes() is [169, 254, ..];

    public bool IsIPv6LinkLocal => Address.IsIPv6LinkLocal;

    public override string ToString() => $"{Address}/{PrefixLength}";
}

/// <summary>IP configuration of one adapter, as reported by Windows. Read-only snapshot.</summary>
public sealed record IpConfiguration
{
    public IReadOnlyList<IpAddressInfo> IPv4Addresses { get; init; } = [];

    public IReadOnlyList<IpAddressInfo> IPv6Addresses { get; init; } = [];

    public IReadOnlyList<IPAddress> Gateways { get; init; } = [];

    public IReadOnlyList<IPAddress> DnsServers { get; init; } = [];

    /// <summary>IPv4 DHCP enabled; null when Windows does not say.</summary>
    public bool? DhcpEnabled { get; init; }

    /// <summary>DHCP server(s) that gave the lease, when Windows reports them.</summary>
    public IReadOnlyList<IPAddress> DhcpServers { get; init; } = [];

    public IPAddress? IPv4Gateway => Gateways.FirstOrDefault(g =>
        g.AddressFamily == AddressFamily.InterNetwork && !g.Equals(IPAddress.Any));
}
