using System.Net;

namespace EvaPulse.Core.Models;

/// <summary>
/// Identifies one measurement context: a probe kind, against one target,
/// through one adapter / source address.
/// </summary>
/// <remarks>
/// Statistics are only ever computed inside a single context. Whenever the adapter,
/// source address, target, DNS query name or binding guarantee changes, a new context
/// (new <see cref="Id"/>) must be created and its statistics start from zero, so
/// measurements of different networks are never mixed.
/// </remarks>
public sealed record MonitoringContext
{
    private MonitoringContext(
        Guid id,
        ProbeKind kind,
        string adapterId,
        string adapterName,
        IPAddress? sourceAddress,
        string target,
        string? dnsQueryName,
        bool interfaceBindingGuaranteed)
    {
        Id = id;
        Kind = kind;
        AdapterId = adapterId;
        AdapterName = adapterName;
        SourceAddress = sourceAddress;
        Target = target;
        DnsQueryName = dnsQueryName;
        InterfaceBindingGuaranteed = interfaceBindingGuaranteed;
    }

    /// <summary>Unique identifier. Two contexts with identical settings still get different IDs.</summary>
    public Guid Id { get; }

    public ProbeKind Kind { get; }

    /// <summary>Stable adapter identifier (Windows interface GUID).</summary>
    public string AdapterId { get; }

    /// <summary>Human readable adapter name, for display only.</summary>
    public string AdapterName { get; }

    /// <summary>Source address the probe is bound to, or null when not bound.</summary>
    public IPAddress? SourceAddress { get; }

    /// <summary>Probe target (IP address or host).</summary>
    public string Target { get; }

    /// <summary>DNS probes only: the name being resolved.</summary>
    public string? DnsQueryName { get; }

    /// <summary>
    /// False when the operating system may route this probe through another interface
    /// than the selected adapter. The UI must say so explicitly.
    /// </summary>
    public bool InterfaceBindingGuaranteed { get; }

    public static MonitoringContext Create(
        ProbeKind kind,
        string adapterId,
        string adapterName,
        IPAddress? sourceAddress,
        string target,
        bool interfaceBindingGuaranteed,
        string? dnsQueryName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adapterId);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        if (kind == ProbeKind.Dns)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(dnsQueryName);
        }
        else if (dnsQueryName is not null)
        {
            throw new ArgumentException("Only DNS contexts have a query name.", nameof(dnsQueryName));
        }

        return new MonitoringContext(
            Guid.NewGuid(),
            kind,
            adapterId,
            adapterName ?? adapterId,
            sourceAddress,
            target,
            dnsQueryName,
            interfaceBindingGuaranteed);
    }
}
