using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Models;

namespace EvaPulse.Platform.Windows;

/// <summary>Creates the real Windows probes used by the monitoring engine.</summary>
public static class WindowsPlatform
{
    /// <summary>Gateway (ICMP), Internet (ICMP) and DNS probes. Dispose the ICMP probes when done.</summary>
    public static IReadOnlyList<IProbe> CreateProbes() =>
    [
        new IcmpProbe(ProbeKind.Gateway),
        new IcmpProbe(ProbeKind.Internet),
        new DnsProbe(),
    ];

    /// <summary>Disposes every probe that holds native resources.</summary>
    public static void DisposeProbes(IEnumerable<IProbe> probes)
    {
        ArgumentNullException.ThrowIfNull(probes);
        foreach (var probe in probes)
        {
            (probe as IDisposable)?.Dispose();
        }
    }
}
