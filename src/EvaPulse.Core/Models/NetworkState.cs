using System.Net;

namespace EvaPulse.Core.Models;

/// <summary>
/// Connectivity and IP configuration of the selected adapter, as reported by the platform layer.
/// </summary>
public sealed record NetworkState
{
    /// <summary>True when the adapter is up and has a usable IPv4 address.</summary>
    public required bool IsConnected { get; init; }

    public required string AdapterId { get; init; }

    public required string AdapterName { get; init; }

    /// <summary>IPv4 address probes are bound to, when known.</summary>
    public IPAddress? SourceAddress { get; init; }

    /// <summary>Global IPv6 address probes to IPv6 targets are bound to, when the adapter has one.</summary>
    public IPAddress? SourceAddressV6 { get; init; }

    /// <summary>IPv4 default gateway of the adapter, when it has one.</summary>
    public IPAddress? Gateway { get; init; }

    /// <summary>DNS servers configured on the adapter, in order of preference.</summary>
    public IReadOnlyList<IPAddress> DnsServers { get; init; } = [];

    /// <summary>
    /// False when the platform cannot guarantee that probes leave through this adapter
    /// (for example when another adapter has a lower route metric).
    /// </summary>
    public bool InterfaceBindingGuaranteed { get; init; }

    public static NetworkState Disconnected(string adapterId, string adapterName) => new()
    {
        IsConnected = false,
        AdapterId = adapterId,
        AdapterName = adapterName,
    };
}
