using EvaPulse.Core.Models;

namespace EvaPulse.Presentation.IpConfig;

/// <summary>Phase 6.2.2-a3: icon family of a network interface.</summary>
public enum AdapterIconKind
{
    /// <summary>Unknown or other interface (generic network icon).</summary>
    Generic,

    /// <summary>Physical wired Ethernet (RJ45).</summary>
    Ethernet,

    /// <summary>Physical Wi-Fi.</summary>
    WiFi,

    /// <summary>Windows reports a tunnel / PPP interface (VPN, IP tunnel).</summary>
    Tunnel,

    /// <summary>Virtual adapter (hypervisor switch, container, VPN client adapter…), by the existing virtual-adapter rule.</summary>
    Virtual,
}

/// <summary>
/// Phase 6.2.2-a3 — interface icons from the adapter metadata Windows gives. Order:
/// 1. tunnel / PPP interface type → Tunnel (only from Windows' interface type, never from a name);
/// 2. the existing virtual-adapter rule of the adapter selector (<see cref="AdapterFilter.IsLikelyVirtual"/>, the same
///    rule that hides virtual adapters from the default list) → Virtual — labelled "Virtual adapter", never "VPN";
/// 3. Wi-Fi → Wi-Fi; Ethernet → RJ45; anything else or unknown → Generic.
/// </summary>
public static class AdapterIcons
{
    public static AdapterIconKind Classify(NetworkAdapterInfo? adapter)
    {
        if (adapter is null)
        {
            return AdapterIconKind.Generic;
        }

        if (adapter.Kind == AdapterKind.Tunnel)
        {
            return AdapterIconKind.Tunnel;
        }

        if (AdapterFilter.IsLikelyVirtual(adapter))
        {
            return AdapterIconKind.Virtual;
        }

        return adapter.Kind switch
        {
            AdapterKind.WiFi => AdapterIconKind.WiFi,
            AdapterKind.Ethernet => AdapterIconKind.Ethernet,
            _ => AdapterIconKind.Generic,
        };
    }

    /// <summary>Theme geometry key of the icon.</summary>
    public static string IconKey(AdapterIconKind kind) => kind switch
    {
        AdapterIconKind.Ethernet => "Icon.Ethernet",
        AdapterIconKind.WiFi => "Icon.Wifi",
        AdapterIconKind.Tunnel => "Icon.Tunnel",
        AdapterIconKind.Virtual => "Icon.VirtualAdapter",
        _ => "Icon.Network",
    };

    /// <summary>Accessible type label.</summary>
    public static string TypeLabel(AdapterIconKind kind) => kind switch
    {
        AdapterIconKind.Ethernet => "Ethernet",
        AdapterIconKind.WiFi => "Wi-Fi",
        AdapterIconKind.Tunnel => "VPN / tunnel",
        AdapterIconKind.Virtual => "Virtual adapter",
        _ => "Network interface",
    };
}
