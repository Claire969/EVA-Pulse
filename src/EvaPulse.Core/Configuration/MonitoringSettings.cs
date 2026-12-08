namespace EvaPulse.Core.Configuration;

/// <summary>
/// User-configurable monitoring settings with the defaults of the V0.1 specification.
/// Persistence (JSON) is implemented in a later phase; this type only defines and validates values.
/// </summary>
public sealed record MonitoringSettings
{
    public static readonly IReadOnlyList<TimeSpan> AllowedIcmpIntervals =
    [
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(200),
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromMilliseconds(1000),
    ];

    public static readonly IReadOnlyList<TimeSpan> AllowedChartHistories =
    [
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
    ];

    public static readonly TimeSpan MinimumDnsInterval = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan MaximumDnsInterval = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MinimumTimeout = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan MaximumTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Adapter chosen by the user (stable Windows interface GUID); null = automatic selection.</summary>
    public string? SelectedAdapterId { get; init; }

    /// <summary>Name of the chosen adapter when it was saved. Display hint only — never used for matching.</summary>
    public string? SelectedAdapterName { get; init; }

    /// <summary>Gateway target override; null = adapter's IPv4 default gateway.</summary>
    public string? GatewayTargetOverride { get; init; }

    public string InternetTarget { get; init; } = "1.1.1.1";

    /// <summary>DNS server override; null = adapter's configured DNS server.</summary>
    public string? DnsServerOverride { get; init; }

    public string DnsQueryHostname { get; init; } = "example.com";

    public TimeSpan IcmpInterval { get; init; } = TimeSpan.FromMilliseconds(200);

    public TimeSpan DnsInterval { get; init; } = TimeSpan.FromMilliseconds(1000);

    public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromMilliseconds(1000);

    public TimeSpan ChartHistory { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Window for rolling statistics. Defaults to the chart history.</summary>
    public TimeSpan StatisticsWindow { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Consecutive failures before a probe is considered down. Spec default: 3.</summary>
    public int ConsecutiveFailureThreshold { get; init; } = 3;

    /// <summary>Rolling failure percentage at or above which a reachable probe is "degraded". Approved default: 5 %.</summary>
    public double DegradedFailurePercent { get; init; } = 5.0;

    /// <summary>
    /// Minimum completed requests in the rolling window before "degraded" may be reported,
    /// so one early failure cannot trigger the state.
    /// </summary>
    public int DegradedMinimumSamples { get; init; } = 20;

    public bool AudibleAlertEnabled { get; init; }

    /// <summary>Optional HTTPS public IP lookup. Disabled by default (Phase 4 decision).</summary>
    public bool PublicIpLookupEnabled { get; init; }

    public bool GatewayProbeEnabled { get; init; } = true;

    public bool InternetProbeEnabled { get; init; } = true;

    public bool DnsProbeEnabled { get; init; } = true;

    /// <summary>Returns every validation error; empty when the settings are valid.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (!AllowedIcmpIntervals.Contains(IcmpInterval))
        {
            errors.Add("ICMP interval must be 100, 200, 500 or 1000 ms.");
        }

        if (DnsInterval < MinimumDnsInterval || DnsInterval > MaximumDnsInterval)
        {
            errors.Add("DNS interval must be between 500 ms and 60 s.");
        }

        if (ProbeTimeout < MinimumTimeout || ProbeTimeout > MaximumTimeout)
        {
            errors.Add("Probe timeout must be between 100 ms and 10 s.");
        }

        if (!AllowedChartHistories.Contains(ChartHistory))
        {
            errors.Add("Chart history must be 30 s, 1 min, 5 min or 15 min.");
        }

        if (StatisticsWindow < TimeSpan.FromSeconds(10) || StatisticsWindow > TimeSpan.FromMinutes(15))
        {
            errors.Add("Statistics window must be between 10 s and 15 min.");
        }

        if (ConsecutiveFailureThreshold is < 1 or > 20)
        {
            errors.Add("Consecutive failure threshold must be between 1 and 20.");
        }

        if (double.IsNaN(DegradedFailurePercent) || DegradedFailurePercent <= 0 || DegradedFailurePercent >= 100)
        {
            errors.Add("Degraded failure percentage must be greater than 0 and less than 100.");
        }

        if (DegradedMinimumSamples is < 1 or > 10_000)
        {
            errors.Add("Degraded minimum sample count must be between 1 and 10000.");
        }

        if (string.IsNullOrWhiteSpace(InternetTarget))
        {
            errors.Add("Internet probe target is required.");
        }
        else if (!IsIpLiteral(InternetTarget))
        {
            errors.Add("Internet probe target must be an IP address (for example 1.1.1.1).");
        }

        if (!string.IsNullOrWhiteSpace(GatewayTargetOverride) && !IsIpLiteral(GatewayTargetOverride))
        {
            errors.Add("Gateway target override must be an IP address.");
        }

        if (!string.IsNullOrWhiteSpace(DnsServerOverride) && !IsIpLiteral(DnsServerOverride))
        {
            errors.Add("DNS server override must be an IP address.");
        }

        if (string.IsNullOrWhiteSpace(DnsQueryHostname) || DnsQueryHostname.Length > 253)
        {
            errors.Add("DNS query hostname is required (max 253 characters).");
        }

        return errors;
    }

    private static bool IsIpLiteral(string value) => System.Net.IPAddress.TryParse(value.Trim(), out _);
}
