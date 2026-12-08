namespace EvaPulse.Core.Models;

/// <summary>The three independent EVA Pulse monitoring probes.</summary>
public enum ProbeKind
{
    /// <summary>ICMP Echo to the selected adapter's default gateway.</summary>
    Gateway,

    /// <summary>ICMP Echo to an Internet target (default 1.1.1.1).</summary>
    Internet,

    /// <summary>Real DNS query to the selected DNS server.</summary>
    Dns,
}

/// <summary>Protocol used by a probe.</summary>
public enum ProbeProtocol
{
    IcmpEcho,
    Dns,
}

public static class ProbeKindExtensions
{
    public static ProbeProtocol Protocol(this ProbeKind kind) => kind switch
    {
        ProbeKind.Gateway => ProbeProtocol.IcmpEcho,
        ProbeKind.Internet => ProbeProtocol.IcmpEcho,
        ProbeKind.Dns => ProbeProtocol.Dns,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
