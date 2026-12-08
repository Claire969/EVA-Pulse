using System.Net;
using System.Net.Sockets;
using EvaPulse.Core.Models;

namespace EvaPulse.Core.Network;

/// <summary>Turns an adapter and its IP configuration into the <see cref="NetworkState"/> the engine uses. Pure.</summary>
public static class NetworkStateMapper
{
    public static NetworkState ToNetworkState(NetworkAdapterInfo adapter, IpConfiguration? configuration)
    {
        ArgumentNullException.ThrowIfNull(adapter);

        var ipv4 = configuration?.IPv4Addresses ?? [];
        if (!adapter.IsUp || configuration is null || ipv4.Count == 0)
        {
            return NetworkState.Disconnected(adapter.Id, adapter.Name);
        }

        // Prefer a real address over a self-assigned 169.254.x.x one.
        var source = (ipv4.FirstOrDefault(a => !a.IsAutomaticPrivate) ?? ipv4[0]).Address;

        // Prefer a global IPv6 address; link-local addresses need a scope and are not used for probes.
        var sourceV6 = configuration.IPv6Addresses
            .Where(a => !a.IsIPv6LinkLocal && !a.Address.IsIPv6SiteLocal)
            .Select(a => a.Address)
            .FirstOrDefault();

        // IPv4 DNS servers first: the DNS probe is bound to the IPv4 source by default.
        var dns = configuration.DnsServers
            .OrderBy(d => d.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .ToArray();

        return new NetworkState
        {
            IsConnected = true,
            AdapterId = adapter.Id,
            AdapterName = adapter.Name,
            SourceAddress = source,
            SourceAddressV6 = sourceV6,
            Gateway = configuration.IPv4Gateway,
            DnsServers = dns,

            // Phase 6.4 review: a source address is not a guaranteed binding (an adapter can use weak host send, and
            // the route can change). Never claimed here; Pulse Core reports the route check per request instead.
            InterfaceBindingGuaranteed = false,
        };
    }

    /// <summary>
    /// True when two states describe the same network for monitoring purposes
    /// (used to raise a change notification only when something relevant changed).
    /// </summary>
    public static bool SameNetwork(NetworkState a, NetworkState b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        return a.IsConnected == b.IsConnected
            && a.AdapterId == b.AdapterId
            && a.AdapterName == b.AdapterName
            && Equals(a.SourceAddress, b.SourceAddress)
            && Equals(a.SourceAddressV6, b.SourceAddressV6)
            && Equals(a.Gateway, b.Gateway)
            && a.InterfaceBindingGuaranteed == b.InterfaceBindingGuaranteed
            && a.DnsServers.SequenceEqual(b.DnsServers);
    }

    /// <summary>Automatic adapter choice: the default-route adapter if it is up, else the first up Ethernet, then Wi-Fi.</summary>
    public static NetworkAdapterInfo? ChooseDefault(IReadOnlyList<NetworkAdapterInfo> adapters)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        return adapters.FirstOrDefault(a => a.IsUp && a.IsDefaultRouteInterface)
            ?? adapters.FirstOrDefault(a => a.IsUp && a.Kind == AdapterKind.Ethernet)
            ?? adapters.FirstOrDefault(a => a.IsUp && a.Kind == AdapterKind.WiFi)
            ?? adapters.FirstOrDefault(a => a.IsUp);
    }

    /// <summary>Parses a probe target; only IP literals are accepted (no hidden DNS lookups).</summary>
    public static bool TryParseTarget(string? text, out IPAddress address)
    {
        address = IPAddress.None;
        if (string.IsNullOrWhiteSpace(text) || !IPAddress.TryParse(text.Trim(), out var parsed))
        {
            return false;
        }

        address = parsed;
        return true;
    }
}
