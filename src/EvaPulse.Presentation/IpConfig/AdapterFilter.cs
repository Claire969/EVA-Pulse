using EvaPulse.Core.Models;

namespace EvaPulse.Presentation.IpConfig;

/// <summary>Which interfaces the IP Configuration selector lists.</summary>
public enum AdapterView
{
    /// <summary>Connected physical Wi-Fi and Ethernet adapters (default).</summary>
    Active,

    /// <summary>Physical Wi-Fi and Ethernet adapters, connected or not (e.g. to preconfigure a disconnected Ethernet port).</summary>
    IncludeInactive,

    /// <summary>Every interface Windows reports (advanced: virtual adapters, VPNs, tunnels…).</summary>
    All,
}

/// <summary>Adapter list filtering for the IP Configuration module. Pure.</summary>
public static class AdapterFilter
{
    /// <summary>Words in the name or description of common virtual / software adapters (Hyper-V vEthernet reports itself as Ethernet).</summary>
    private static readonly string[] VirtualMarkers =
    [
        "virtual", "hyper-v", "vethernet", "vmware", "virtualbox", "vbox", "tap-", "tap adapter", "wintun", "wireguard",
        "npcap", "loopback", "bluetooth", "wan miniport", "teredo", "isatap", "6to4", "tunnel", "docker", "wsl",
        "openvpn", "zerotier", "tailscale", "anyconnect", "fortinet", "pangp", "zscaler", "kernel debug", "wi-fi direct",
    ];

    /// <summary>True for adapters that look virtual or software-only.</summary>
    /// <param name="adapter">Adapter.</param>
    public static bool IsLikelyVirtual(NetworkAdapterInfo adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        var text = (adapter.Name + " " + adapter.Description).ToLowerInvariant();
        return VirtualMarkers.Any(text.Contains);
    }

    /// <summary>Physical Wi-Fi or Ethernet.</summary>
    /// <param name="adapter">Adapter.</param>
    public static bool IsPhysical(NetworkAdapterInfo adapter) =>
        adapter.Kind is AdapterKind.WiFi or AdapterKind.Ethernet && !IsLikelyVirtual(adapter);

    /// <summary>
    /// The adapters to list for <paramref name="view"/>. The monitored adapter (<paramref name="selectedId"/>) is always kept
    /// so the selector never silently shows another one.
    /// </summary>
    /// <param name="adapters">All adapters known.</param>
    /// <param name="view">Selector option.</param>
    /// <param name="selectedId">Currently monitored adapter.</param>
    public static IReadOnlyList<NetworkAdapterInfo> Apply(IEnumerable<NetworkAdapterInfo> adapters, AdapterView view, string? selectedId)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        return adapters.Where(a =>
                string.Equals(a.Id, selectedId, StringComparison.OrdinalIgnoreCase)
                || view switch
                {
                    AdapterView.All => true,
                    AdapterView.IncludeInactive => IsPhysical(a),
                    _ => IsPhysical(a) && a.IsUp,
                })
            .OrderByDescending(a => a.IsDefaultRouteInterface)
            .ThenByDescending(a => a.IsUp)
            .ThenBy(a => a.Kind == AdapterKind.Ethernet ? 0 : a.Kind == AdapterKind.WiFi ? 1 : 2)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>Default choice: the connected physical adapter carrying the default route, else any connected physical one.</summary>
    /// <param name="adapters">All adapters known.</param>
    public static NetworkAdapterInfo? DefaultChoice(IEnumerable<NetworkAdapterInfo> adapters) =>
        Apply(adapters, AdapterView.Active, null).FirstOrDefault();
}
