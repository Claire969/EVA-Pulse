using System.Net;
using EvaPulse.Core.Configuration;
using System.Net.Sockets;
using EvaPulse.Core.Models;
using EvaPulse.Core.Network;

namespace EvaPulse.Core.Monitoring;

/// <summary>
/// Everything that identifies what a probe measures. Two equal targets describe the same
/// measurement; any difference requires a new <see cref="MonitoringContext"/>.
/// </summary>
public sealed record ProbeTarget(
    ProbeKind Kind,
    string AdapterId,
    string AdapterName,
    IPAddress? SourceAddress,
    string Target,
    string? DnsQueryName,
    bool InterfaceBindingGuaranteed)
{
    public MonitoringContext CreateContext() =>
        MonitoringContext.Create(Kind, AdapterId, AdapterName, SourceAddress, Target, InterfaceBindingGuaranteed, DnsQueryName);
}

/// <summary>Outcome of target resolution: a target, or the reason there is none.</summary>
public sealed record ProbeTargetResolution(ProbeTarget? Target, ProbeIdleReason Reason)
{
    public static ProbeTargetResolution Of(ProbeTarget target) => new(target, ProbeIdleReason.None);

    public static ProbeTargetResolution None(ProbeIdleReason reason) => new(null, reason);
}

/// <summary>Why a running probe is currently not sending requests.</summary>
public enum ProbeIdleReason
{
    None,
    NetworkDisconnected,
    NoDefaultGateway,
    NoDnsServer,

    /// <summary>The target is an IPv6 address but the adapter has no global IPv6 address to send from.</summary>
    NoIPv6Address,

    /// <summary>The configured target is not an IP address.</summary>
    InvalidTarget,
}

/// <summary>Resolves probe targets from the adapter state and the user settings.</summary>
public static class ProbeTargetResolver
{
    public static ProbeTargetResolution Resolve(ProbeKind kind, NetworkState state, MonitoringSettings settings)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(settings);

        if (!state.IsConnected)
        {
            // No request is sent and no sample is produced while disconnected.
            return ProbeTargetResolution.None(ProbeIdleReason.NetworkDisconnected);
        }

        string? target;
        string? dnsName = null;
        switch (kind)
        {
            case ProbeKind.Gateway:
                target = NullIfBlank(settings.GatewayTargetOverride) ?? state.Gateway?.ToString();
                if (target is null)
                {
                    return ProbeTargetResolution.None(ProbeIdleReason.NoDefaultGateway);
                }

                break;

            case ProbeKind.Internet:
                target = settings.InternetTarget.Trim();
                break;

            case ProbeKind.Dns:
                target = NullIfBlank(settings.DnsServerOverride) ?? state.DnsServers.FirstOrDefault()?.ToString();
                if (target is null)
                {
                    return ProbeTargetResolution.None(ProbeIdleReason.NoDnsServer);
                }

                dnsName = settings.DnsQueryHostname.Trim();
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }

        // Only IP literals are probed: a host name would need a hidden DNS lookup through any adapter.
        if (!NetworkStateMapper.TryParseTarget(target, out var address))
        {
            return ProbeTargetResolution.None(ProbeIdleReason.InvalidTarget);
        }

        // Send from the adapter's address of the same family; never fall back to another adapter.
        var source = address.AddressFamily == AddressFamily.InterNetworkV6 ? state.SourceAddressV6 : state.SourceAddress;
        if (source is null && address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return ProbeTargetResolution.None(ProbeIdleReason.NoIPv6Address);
        }

        return ProbeTargetResolution.Of(new ProbeTarget(
            kind,
            state.AdapterId,
            state.AdapterName,
            source,
            address.ToString(),
            dnsName,
            state.InterfaceBindingGuaranteed && source is not null));
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
