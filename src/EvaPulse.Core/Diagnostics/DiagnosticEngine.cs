using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;

namespace EvaPulse.Core.Diagnostics;

/// <summary>Overall interpretation of the three probes.</summary>
public enum NetworkDiagnosis
{
    MonitoringStopped,
    NetworkDisconnected,
    NothingToMonitor,
    LocalProbeError,
    CollectingData,
    Operational,
    ConnectionDegraded,
    PossibleLocalNetworkIssue,
    PossibleInternetIssue,
    PossibleConnectivityIssue,
    PossibleDnsIssue,
    PossibleIcmpFiltering,
    GatewayIcmpUnavailable,
}

/// <summary>How sure the diagnosis is.</summary>
public enum Certainty
{
    /// <summary>A measured or reported fact (stopped, disconnected, failures counted...).</summary>
    Observed,

    /// <summary>A probable cause deduced from the measurements. Always worded as a possibility.</summary>
    Hint,
}

/// <summary>Result of one evaluation. Show <see cref="DiagnosticReport.Probes"/> (facts) separately from <see cref="DiagnosticReport.Headline"/> (interpretation).</summary>
public sealed record DiagnosticReport(
    NetworkDiagnosis Diagnosis,
    Severity Severity,
    Certainty Certainty,
    string Headline,
    string Explanation,
    IReadOnlyDictionary<ProbeKind, ProbeAssessment> Probes);

/// <summary>
/// Turns a <see cref="MonitoringSnapshot"/> into a diagnosis using the unified truth table
/// documented in docs/ARCHITECTURE.md. Pure: same snapshot in, same report out.
/// </summary>
/// <remarks>
/// Rules are evaluated top to bottom; the first one that matches wins.
/// G, I, D = Gateway, Internet, DNS. "Up" = responding or degraded. "Down" = no response to the
/// last 3 requests. "DNS reachable" = the DNS server answers (even if resolution fails).
/// Probable causes are always worded "Possible…", "…may…" or "…probably…": never as certainties.
/// </remarks>
public sealed class DiagnosticEngine
{
    public DiagnosticEngine(DiagnosticOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
    }

    public DiagnosticOptions Options { get; }

    public DiagnosticReport Evaluate(MonitoringSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var probes = new Dictionary<ProbeKind, ProbeAssessment>();
        foreach (var (kind, probe) in snapshot.Probes)
        {
            probes[kind] = ProbeAssessor.Assess(probe, Options);
        }

        return Decide(snapshot.State == MonitoringState.Running, probes);
    }

    /// <summary>The unified truth table. Public so every row can be tested directly.</summary>
    public static DiagnosticReport Decide(bool running, IReadOnlyDictionary<ProbeKind, ProbeAssessment> probes)
    {
        ArgumentNullException.ThrowIfNull(probes);

        var g = Get(probes, ProbeKind.Gateway);
        var i = Get(probes, ProbeKind.Internet);
        var d = Get(probes, ProbeKind.Dns);
        var all = new[] { g, i, d };
        var enabled = all.Where(p => p.Health != ProbeHealth.Disabled).ToArray();

        DiagnosticReport Report(NetworkDiagnosis diagnosis, Severity severity, Certainty certainty, string headline, string explanation) =>
            new(diagnosis, severity, certainty, headline, explanation, probes);

        // R1 — Monitoring stopped.
        if (!running)
        {
            return Report(NetworkDiagnosis.MonitoringStopped, Severity.Information, Certainty.Observed,
                "Monitoring stopped", "Press Start to monitor the network.");
        }

        // R2 — Nothing enabled.
        if (enabled.Length == 0)
        {
            return Report(NetworkDiagnosis.NothingToMonitor, Severity.Information, Certainty.Observed,
                "No probe enabled", "Enable at least one probe in Settings.");
        }

        // R3 — The adapter reports no connection (a fact from Windows, not a guess).
        if (enabled.All(p => p.Health == ProbeHealth.Idle && p.IdleReason == ProbeIdleReason.NetworkDisconnected))
        {
            return Report(NetworkDiagnosis.NetworkDisconnected, Severity.Error, Certainty.Observed,
                "Network disconnected", "The selected adapter has no connection. Probes are paused; nothing is counted as packet loss.");
        }

        // R4 — EVA Pulse cannot send requests from this computer.
        var local = enabled.Where(p => p.Health == ProbeHealth.LocalProbeError).ToArray();
        if (local.Length > 0)
        {
            return Report(NetworkDiagnosis.LocalProbeError, Severity.Error, Certainty.Observed,
                "Probe error on this computer",
                $"{Names(local)}: requests could not be sent from this computer. This is a local problem (adapter, firewall, driver), not packet loss on the network.");
        }

        // R5 — No measurement-based verdict yet.
        if (!all.Any(p => p.HasVerdict))
        {
            return Report(NetworkDiagnosis.CollectingData, Severity.Information, Certainty.Observed,
                "Collecting data", "Waiting for the first probe results.");
        }

        var dnsReachable = d.IsUp || d.Health == ProbeHealth.DnsResolutionFailing;

        // R6 — Gateway and Internet silent, DNS silent or not measured.
        if (g.IsDown && i.IsDown && !dnsReachable)
        {
            return Report(NetworkDiagnosis.PossibleLocalNetworkIssue, Severity.Error, Certainty.Hint,
                "Possible local network issue",
                "Neither the gateway, the Internet target nor the DNS server answers. The problem is probably between this computer and the gateway (Wi-Fi, cable, switch, VLAN).");
        }

        // R7 — Gateway and Internet silent, but the DNS server answers.
        if (g.IsDown && i.IsDown && dnsReachable)
        {
            return Report(NetworkDiagnosis.PossibleIcmpFiltering, Severity.Warning, Certainty.Hint,
                "ICMP may be filtered",
                "Ping gets no answer, but the DNS server does, so the local network works. ICMP is probably filtered on this network. If the DNS server is local, the Internet link may also be down.");
        }

        // The gateway is silent to ping but traffic passes (Internet or DNS server answers): ICMP is
        // probably filtered. This is not proof that the gateway is fully healthy; it only means the
        // later rules should not blame the gateway for the other probes' results.
        var gatewayFiltersPing = g.IsDown && (i.IsUp || dnsReachable);
        var dnsFailing = d.IsDown || d.Health == ProbeHealth.DnsResolutionFailing;

        // R8 — Gateway silent, everything else fine.
        if (gatewayFiltersPing && !dnsFailing)
        {
            return Report(NetworkDiagnosis.GatewayIcmpUnavailable, Severity.Information, Certainty.Hint,
                "Gateway may not respond to ping",
                "The gateway does not answer ICMP while traffic still passes, so ICMP is probably filtered on the gateway. This does not prove the gateway is fully healthy.");
        }

        // R9 — Gateway silent and nothing shows that the network works.
        if (g.IsDown && !gatewayFiltersPing)
        {
            return Report(NetworkDiagnosis.PossibleLocalNetworkIssue, Severity.Error, Certainty.Hint,
                "Possible local network issue",
                "The gateway does not answer and no other probe shows that the network works. The gateway may also simply filter ping.");
        }

        // R10 — Internet silent and DNS failing or not measured.
        if (i.IsDown && !d.IsUp)
        {
            return g.IsUp || gatewayFiltersPing
                ? Report(NetworkDiagnosis.PossibleInternetIssue, Severity.Error, Certainty.Hint,
                    "Possible Internet connectivity issue",
                    "The gateway answers but the Internet target does not, and DNS resolution is not working either. The problem may be upstream of the gateway (Internet link, provider, firewall). A DNS error alone does not prove an Internet outage.")
                : Report(NetworkDiagnosis.PossibleConnectivityIssue, Severity.Error, Certainty.Hint,
                    "Possible connectivity issue",
                    "The Internet target does not answer and DNS does not work. The gateway is not measured, so the problem cannot be located.");
        }

        // R11 — Internet silent, DNS works.
        if (i.IsDown)
        {
            return Report(NetworkDiagnosis.PossibleIcmpFiltering, Severity.Warning, Certainty.Hint,
                "Internet target may filter ping",
                "The Internet target does not answer ICMP, but DNS resolution works. ICMP may be filtered upstream. If the DNS server is local, the Internet link may also be down.");
        }

        // R12 — DNS server silent, the rest works.
        if (d.IsDown)
        {
            return Report(NetworkDiagnosis.PossibleDnsIssue, Severity.Error, Certainty.Hint,
                "Possible DNS issue",
                "The DNS server does not answer while the network itself works. Names may fail to resolve for users.");
        }

        // R13 — DNS server answers but cannot resolve.
        if (d.Health == ProbeHealth.DnsResolutionFailing)
        {
            return Report(NetworkDiagnosis.PossibleDnsIssue, Severity.Warning, Certainty.Hint,
                "Possible DNS issue",
                "The DNS server answers, but resolution fails (for example SERVFAIL). The server may have a problem or may be unable to reach its upstream servers.");
        }

        // R14 — Everything answers, but with too many failures somewhere.
        var degraded = all.Where(p => p.Health == ProbeHealth.Degraded).ToArray();
        if (degraded.Length > 0)
        {
            return Report(NetworkDiagnosis.ConnectionDegraded, Severity.Warning, Certainty.Observed,
                "Connection degraded",
                $"{Names(degraded)}: up to {Format(degraded.Max(p => p.RollingNetworkFailurePercent ?? 0))} % of requests failed in the statistics window, although the targets still answer. Users may notice slowness or short interruptions.");
        }

        // R15 — All measured probes answer normally.
        var notMeasured = enabled.Where(p => !p.HasVerdict).ToArray();
        return Report(NetworkDiagnosis.Operational, Severity.Success, Certainty.Observed,
            "Network operational",
            notMeasured.Length == 0
                ? "Gateway, Internet and DNS answer normally."
                : $"The measured probes answer normally. Not measured: {Names(notMeasured)}.");
    }

    private static ProbeAssessment Get(IReadOnlyDictionary<ProbeKind, ProbeAssessment> probes, ProbeKind kind) =>
        probes.TryGetValue(kind, out var assessment)
            ? assessment
            : new ProbeAssessment(kind, ProbeHealth.Disabled, "Disabled in settings");

    private static string Names(IEnumerable<ProbeAssessment> probes) =>
        string.Join(", ", probes.Select(p => p.DisplayName));

    private static string Format(double value) =>
        value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
}
