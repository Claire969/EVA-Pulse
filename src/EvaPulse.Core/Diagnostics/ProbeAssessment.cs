using System.Globalization;
using EvaPulse.Core.Configuration;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;

namespace EvaPulse.Core.Diagnostics;

/// <summary>Thresholds used by the diagnostic rules.</summary>
/// <param name="ConsecutiveFailureThreshold">Failures in a row before a probe is "not responding" (spec: 3).</param>
/// <param name="DegradedFailurePercent">Rolling network failure rate that makes a probe "degraded" (approved: 5 %).</param>
/// <param name="DegradedMinimumSamples">Requests sent on the network in the rolling window before "degraded" can be declared (approved: 20).</param>
public sealed record DiagnosticOptions(int ConsecutiveFailureThreshold, double DegradedFailurePercent, int DegradedMinimumSamples)
{
    public static DiagnosticOptions Default { get; } = From(new MonitoringSettings());

    public static DiagnosticOptions From(MonitoringSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new DiagnosticOptions(settings.ConsecutiveFailureThreshold, settings.DegradedFailurePercent, settings.DegradedMinimumSamples);
    }
}

/// <summary>
/// What we actually measured for one probe — before any interpretation.
/// </summary>
public enum ProbeHealth
{
    /// <summary>Turned off in settings.</summary>
    Disabled,

    /// <summary>Monitoring is stopped.</summary>
    Stopped,

    /// <summary>Running but nothing to probe (disconnected, no gateway, no DNS server).</summary>
    Idle,

    /// <summary>Not enough results yet to say anything.</summary>
    WaitingForData,

    /// <summary>The target answers.</summary>
    Responding,

    /// <summary>The target answers, but too many requests failed in the rolling window.</summary>
    Degraded,

    /// <summary>No answer to the last N requests (N = consecutive-failure threshold).</summary>
    NotResponding,

    /// <summary>DNS only: the server answers, but the last N queries did not resolve (SERVFAIL, REFUSED, NXDOMAIN...).</summary>
    DnsResolutionFailing,

    /// <summary>
    /// Requests could not be sent from this computer (local error), or the probe implementation
    /// stopped returning. A problem here, <b>not</b> packet loss on the network.
    /// </summary>
    LocalProbeError,
}

/// <summary>Measured status of one probe, with a short human-readable summary.</summary>
public sealed record ProbeAssessment(
    ProbeKind Kind,
    ProbeHealth Health,
    string Summary,
    ProbeIdleReason IdleReason = ProbeIdleReason.None,
    double? RollingNetworkFailurePercent = null)
{
    /// <summary>Answers normally or with some failures.</summary>
    public bool IsUp => Health is ProbeHealth.Responding or ProbeHealth.Degraded;

    /// <summary>No answer from the target.</summary>
    public bool IsDown => Health == ProbeHealth.NotResponding;

    /// <summary>We have a measurement-based opinion about this target (up, degraded, down or DNS failing).</summary>
    public bool HasVerdict => IsUp || IsDown || Health == ProbeHealth.DnsResolutionFailing;

    public string DisplayName => Kind switch
    {
        ProbeKind.Gateway => "Gateway",
        ProbeKind.Internet => "Internet",
        _ => "DNS",
    };
}

/// <summary>Turns a <see cref="ProbeSnapshot"/> into a <see cref="ProbeAssessment"/>. Pure and deterministic.</summary>
public static class ProbeAssessor
{
    public static ProbeAssessment Assess(ProbeSnapshot probe, DiagnosticOptions options)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(options);

        var kind = probe.Kind;
        var n = options.ConsecutiveFailureThreshold;

        switch (probe.Status)
        {
            case ProbeRunStatus.Disabled:
                return new(kind, ProbeHealth.Disabled, "Disabled in settings");
            case ProbeRunStatus.Stopped:
                return new(kind, ProbeHealth.Stopped, "Monitoring stopped");
            case ProbeRunStatus.Idle:
                return new(kind, ProbeHealth.Idle, IdleText(probe.IdleReason), probe.IdleReason);
        }

        var stats = probe.Statistics;
        if (stats is null)
        {
            return new(kind, ProbeHealth.WaitingForData, "Waiting for the first results");
        }

        if (probe.SendingSuspended)
        {
            return new(kind, ProbeHealth.LocalProbeError,
                "The probe is not returning from earlier requests; sending is paused (local problem, not packet loss)");
        }

        if (stats.ConsecutiveLocalErrors >= n)
        {
            return new(kind, ProbeHealth.LocalProbeError,
                Text($"The last {stats.ConsecutiveLocalErrors} requests could not be sent from this computer (local error, not packet loss)"));
        }

        if (stats.ConsecutiveFailures >= n)
        {
            if (kind == ProbeKind.Dns && stats.ConsecutiveNoResponse < n)
            {
                return new(kind, ProbeHealth.DnsResolutionFailing,
                    Text($"The DNS server answers, but the last {stats.ConsecutiveFailures} queries did not resolve"));
            }

            return new(kind, ProbeHealth.NotResponding,
                Text($"No response to the last {stats.ConsecutiveFailures} requests"));
        }

        if (stats.Session.Completed == 0)
        {
            return new(kind, ProbeHealth.WaitingForData, "Waiting for the first results");
        }

        var rolling = stats.Rolling;
        var windowSeconds = stats.RollingWindow.TotalSeconds;
        if (rolling.NetworkAttempts >= options.DegradedMinimumSamples
            && rolling.NetworkFailurePercent is { } failurePercent
            && failurePercent >= options.DegradedFailurePercent)
        {
            return new(kind, ProbeHealth.Degraded,
                Text($"{failurePercent:0.0} % of {rolling.NetworkAttempts} requests failed over the last {windowSeconds:0} s"),
                RollingNetworkFailurePercent: failurePercent);
        }

        var summary = stats.ConsecutiveFailures > 0
            ? Text($"Responding ({stats.ConsecutiveFailures} recent failure(s))")
            : "Responding";
        return new(kind, ProbeHealth.Responding, summary, RollingNetworkFailurePercent: rolling.NetworkFailurePercent);
    }

    public static string IdleText(ProbeIdleReason reason) => reason switch
    {
        ProbeIdleReason.NetworkDisconnected => "Network disconnected",
        ProbeIdleReason.NoDefaultGateway => "No IPv4 default gateway on this adapter",
        ProbeIdleReason.NoDnsServer => "No DNS server configured on this adapter",
        ProbeIdleReason.NoIPv6Address => "The target is IPv6 but this adapter has no global IPv6 address",
        ProbeIdleReason.InvalidTarget => "The configured target is not an IP address",
        _ => "Not probing",
    };

    private static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
