using EvaPulse.Core.Diagnostics;
using EvaPulse.Core.Dns;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Statistics;

namespace EvaPulse.Presentation;

/// <summary>Everything one probe card shows. Built by <see cref="ProbePanelMapper"/>; pure data.</summary>
public sealed record ProbePanelState
{
    public required ProbeKind Kind { get; init; }
    public required string Title { get; init; }
    public required string Method { get; init; }
    public required string Target { get; init; }
    public string? BindingWarning { get; init; }

    /// <summary>Short state: "Responding", "Collecting data", "Not responding"…</summary>
    public required string Health { get; init; }
    public required string Summary { get; init; }
    public required StatusKind HealthKind { get; init; }

    public required string Current { get; init; }
    public required StatusKind CurrentKind { get; init; }

    public required string RollingTitle { get; init; }
    public required string Minimum { get; init; }
    public required string Average { get; init; }
    public required string Maximum { get; init; }
    public required string Jitter { get; init; }

    /// <summary>"Packet loss" for ICMP, "Query failures" for DNS.</summary>
    public required string FailureLabel { get; init; }
    public required string RollingFailures { get; init; }

    public required string Sent { get; init; }
    public required string Succeeded { get; init; }
    public required string Failed { get; init; }
    public required string SessionFailures { get; init; }

    /// <summary>Requests that could not be sent from this computer — shown apart, never as loss.</summary>
    public required string LocalErrors { get; init; }
    public required bool HasLocalErrors { get; init; }

    /// <summary>DNS only: share of queries the server did not answer at all.</summary>
    public string? ServerSilence { get; init; }

    public required bool IsStale { get; init; }

    /// <summary>"Previous connection — as of 11:24:15": shown in grey with stale figures.</summary>
    public string? StaleNote { get; init; }

    public required string Since { get; init; }
}

/// <summary>Maps engine snapshots to probe cards. Pure and deterministic.</summary>
public static class ProbePanelMapper
{
    public static string TitleOf(ProbeKind kind) => kind switch
    {
        ProbeKind.Gateway => "Gateway",
        ProbeKind.Internet => "Internet",
        _ => "DNS",
    };

    /// <summary>
    /// Phase 6.4 review: Classic probes are not refused on another route (Automatic), so the card says what the route
    /// check found — never that binding is guaranteed. A match is a route check (no warning), not a packet capture.
    /// </summary>
    internal static string? BindingWarningOf(EvaPulse.Core.Pulse.RouteVerdict route, bool bindingGuaranteed) => route switch
    {
        EvaPulse.Core.Pulse.RouteVerdict.Matched => null,
        EvaPulse.Core.Pulse.RouteVerdict.Mismatch => "Windows routes these probes through another adapter: results may not reflect the selected adapter",
        EvaPulse.Core.Pulse.RouteVerdict.Unavailable => "Route from the selected adapter could not be verified: results may not reflect it",
        _ => bindingGuaranteed ? null : "Routing through the selected adapter is not verified",
    };

    public static ProbePanelState Map(ProbeSnapshot probe, ProbeAssessment assessment, bool monitoringRunning)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(assessment);

        var stats = probe.Statistics;
        var isDns = probe.Kind == ProbeKind.Dns;
        var (health, kind) = HealthOf(assessment.Health, monitoringRunning);
        var stale = probe.StatisticsStale;
        var rolling = stats?.Rolling;
        var session = stats?.Session;

        return new ProbePanelState
        {
            Kind = probe.Kind,
            Title = TitleOf(probe.Kind),
            Method = isDns ? $"DNS query {stats?.Context.DnsQueryName ?? string.Empty}".TrimEnd() : "ICMP echo",
            Target = stats?.Context.Target ?? Format.None,
            BindingWarning = stale || stats is null ? null : BindingWarningOf(probe.Route, stats.Context.InterfaceBindingGuaranteed),
            Health = health,
            Summary = assessment.Health == ProbeHealth.WaitingForData && monitoringRunning ? "Waiting for the first results" : assessment.Summary,
            HealthKind = stale ? StatusKind.Stale : kind,
            Current = CurrentText(stats?.Latest),
            CurrentKind = stale ? StatusKind.Stale : CurrentKindOf(stats?.Latest),
            RollingTitle = stats is null ? "Last 60 s" : $"Last {stats.RollingWindow.TotalSeconds:0} s",
            Minimum = Format.Latency(rolling?.Latency?.MinimumMs),
            Average = Format.Latency(rolling?.Latency?.AverageMs),
            Maximum = Format.Latency(rolling?.Latency?.MaximumMs),
            Jitter = Format.Latency(rolling?.Latency?.JitterMs),
            FailureLabel = isDns ? "Query failures" : "Packet loss",
            RollingFailures = Format.Percent(rolling?.NetworkFailurePercent),
            Sent = stats is null ? Format.None : Format.Count(stats.Sent),
            Succeeded = session is null ? Format.None : Format.Count(session.Succeeded),
            Failed = session is null ? Format.None : Format.Count(session.Failed - session.LocalErrors),
            SessionFailures = Format.Percent(session?.NetworkFailurePercent),
            LocalErrors = session is null ? Format.None : Format.Count(session.LocalErrors),
            HasLocalErrors = session is { LocalErrors: > 0 },
            ServerSilence = isDns && session is not null ? Format.Percent(session.NoResponsePercent) : null,
            IsStale = stale,
            StaleNote = !stale
                ? null
                : probe.StatisticsFromEndedContext
                    ? $"Previous connection — as of {StaleTime(probe)}"
                    : $"Monitoring stopped — as of {StaleTime(probe)}",
            Since = stats is null ? Format.None : Format.Duration(stats.Duration),
        };
    }

    private static string StaleTime(ProbeSnapshot probe) =>
        probe.StatisticsEndedAtUtc is { } ended ? Format.LocalTime(ended) : "unknown time";

    /// <summary>Short health label and colour. "Collecting data" is explicit while waiting for results.</summary>
    public static (string Text, StatusKind Kind) HealthOf(ProbeHealth health, bool monitoringRunning) => health switch
    {
        ProbeHealth.Responding => ("Responding", StatusKind.Good),
        ProbeHealth.Degraded => ("Degraded", StatusKind.Warning),
        ProbeHealth.NotResponding => ("Not responding", StatusKind.Error),
        ProbeHealth.DnsResolutionFailing => ("Resolution failing", StatusKind.Error),
        ProbeHealth.LocalProbeError => ("Probe error (local)", StatusKind.Warning),
        ProbeHealth.WaitingForData when monitoringRunning => ("Collecting data", StatusKind.Info),
        ProbeHealth.WaitingForData => ("No data", StatusKind.Neutral),
        ProbeHealth.Idle => ("Paused", StatusKind.Neutral),
        ProbeHealth.Disabled => ("Disabled", StatusKind.Neutral),
        _ => ("Stopped", StatusKind.Neutral),
    };

    /// <summary>Latest result: a latency only when the target answered; never "0 ms" for a timeout.</summary>
    public static string CurrentText(ProbeResult? latest)
    {
        if (latest is null)
        {
            return Format.None;
        }

        if (latest.RoundTripTime is { } rtt)
        {
            return latest.Outcome == ProbeOutcome.Success
                ? Format.Latency(rtt)
                : $"{Format.Latency(rtt)} ({(latest.DnsResponseCode is { } rcode ? DnsMessage.RcodeName(rcode) : "error")})";
        }

        return latest.Outcome switch
        {
            ProbeOutcome.Timeout => "Timeout",
            ProbeOutcome.IcmpUnreachable => "Unreachable",
            ProbeOutcome.LocalError => "Local error",
            _ => Format.None,
        };
    }

    private static StatusKind CurrentKindOf(ProbeResult? latest) => latest switch
    {
        null => StatusKind.Neutral,
        { Outcome: ProbeOutcome.Success } => StatusKind.Good,
        { Outcome: ProbeOutcome.LocalError } => StatusKind.Warning,
        _ => StatusKind.Error,
    };
}

/// <summary>The diagnostic banner: interpretation, kept separate from measured facts.</summary>
/// <param name="Headline">e.g. "Possible DNS issue".</param>
/// <param name="Explanation">One or two sentences.</param>
/// <param name="Kind">Colour.</param>
/// <param name="CertaintyLabel">"Measured" or "Probable cause — not a certainty".</param>
public sealed record DiagnosticBanner(string Headline, string Explanation, StatusKind Kind, string CertaintyLabel)
{
    public static DiagnosticBanner From(DiagnosticReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var kind = report.Diagnosis switch
        {
            NetworkDiagnosis.CollectingData => StatusKind.Info,
            NetworkDiagnosis.MonitoringStopped or NetworkDiagnosis.NothingToMonitor => StatusKind.Neutral,
            _ => report.Severity switch
            {
                Severity.Success => StatusKind.Good,
                Severity.Warning => StatusKind.Warning,
                Severity.Error => StatusKind.Error,
                _ => StatusKind.Neutral,
            },
        };

        return new DiagnosticBanner(
            report.Headline,
            report.Explanation,
            kind,
            report.Certainty == Certainty.Hint ? "Probable cause — not a certainty" : "Measured");
    }
}

/// <summary>Colour of the tray heartbeat.</summary>
public enum TrayState
{
    /// <summary>Grey: monitoring stopped.</summary>
    Stopped,

    /// <summary>Grey-blue: running but no verdict yet (collecting data, nothing enabled).</summary>
    Unknown,

    /// <summary>Cyan.</summary>
    Healthy,

    /// <summary>Orange.</summary>
    Degraded,

    /// <summary>Red.</summary>
    Problem,
}

/// <summary>Tray icon state and Quick View tooltip. Pure; uses only data the UI already has (no extra probes).</summary>
public static class TrayPresentation
{
    /// <summary>Windows limits notification-area tooltips to 127 characters.</summary>
    public const int MaximumTooltipLength = 127;

    public static TrayState StateOf(DiagnosticReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return report.Diagnosis switch
        {
            NetworkDiagnosis.MonitoringStopped => TrayState.Stopped,
            NetworkDiagnosis.CollectingData or NetworkDiagnosis.NothingToMonitor => TrayState.Unknown,
            NetworkDiagnosis.Operational or NetworkDiagnosis.GatewayIcmpUnavailable => TrayState.Healthy,
            NetworkDiagnosis.ConnectionDegraded or NetworkDiagnosis.PossibleIcmpFiltering => TrayState.Degraded,
            NetworkDiagnosis.PossibleDnsIssue => report.Severity == Severity.Error ? TrayState.Problem : TrayState.Degraded,
            _ => TrayState.Problem,
        };
    }

    /// <summary>Plain-English state name for accessibility (tooltips and screen readers).</summary>
    public static string Describe(TrayState state) => state switch
    {
        TrayState.Stopped => "Monitoring stopped",
        TrayState.Unknown => "Collecting data",
        TrayState.Healthy => "Network operational",
        TrayState.Degraded => "Attention needed",
        _ => "Network problem",
    };

    /// <summary>
    /// Quick View text, at most 127 characters, most important first:
    /// diagnosis, adapter / Wi-Fi, IP, then gateway and Internet latency and loss while monitoring.
    /// </summary>
    public static string QuickView(
        string headline,
        string? adapter,
        string? wifi,
        string? localIp,
        string? publicIp,
        string? gateway,
        string? internet)
    {
        var lines = new List<string> { "EVA Pulse — " + headline };
        if (!string.IsNullOrWhiteSpace(adapter))
        {
            lines.Add(string.IsNullOrWhiteSpace(wifi) ? adapter : $"{adapter}: {wifi}");
        }

        if (!string.IsNullOrWhiteSpace(localIp))
        {
            lines.Add(string.IsNullOrWhiteSpace(publicIp) ? $"IP {localIp}" : $"IP {localIp} / {publicIp}");
        }

        if (!string.IsNullOrWhiteSpace(gateway))
        {
            lines.Add("GW " + gateway);
        }

        if (!string.IsNullOrWhiteSpace(internet))
        {
            lines.Add("NET " + internet);
        }

        // Drop the least important lines first, then truncate.
        while (lines.Count > 1 && string.Join('\n', lines).Length > MaximumTooltipLength)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var text = string.Join('\n', lines);
        return text.Length <= MaximumTooltipLength ? text : string.Concat(text.AsSpan(0, MaximumTooltipLength - 1), "…");
    }

    /// <summary>"12 ms, 0.0 % loss" for the tray, from a probe card.</summary>
    public static string? ProbeLine(ProbePanelState? panel) =>
        panel is null || panel.IsStale || panel.Current == Format.None ? null : $"{panel.Current}, {panel.RollingFailures} loss";
}
