using System.Globalization;
using EvaPulse.Core.Configuration;
using EvaPulse.Core.Events;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Network;

namespace EvaPulse.Core.Settings;

/// <summary>How the saved adapter was resolved at startup.</summary>
public enum AdapterSelectionStatus
{
    /// <summary>The saved adapter exists and is used.</summary>
    Saved,

    /// <summary>The saved adapter is not present: automatic choice for now, saved choice kept for later.</summary>
    SavedAdapterMissing,

    /// <summary>No adapter saved: automatic choice.</summary>
    Automatic,

    /// <summary>No usable adapter at all.</summary>
    NoAdapter,
}

/// <summary>Adapter to monitor, with an explanation for the user.</summary>
/// <param name="Adapter">Adapter to use, or null when none is usable.</param>
/// <param name="Status">How it was chosen.</param>
/// <param name="Message">Plain-English explanation (always shown when the saved adapter is missing).</param>
public sealed record AdapterSelection(NetworkAdapterInfo? Adapter, AdapterSelectionStatus Status, string Message)
{
    /// <summary>
    /// Matches the saved adapter by its stable identifier (interface GUID), never by position or name.
    /// A missing saved adapter is reported explicitly; the saved choice is not overwritten, so it is used
    /// again as soon as the adapter comes back.
    /// </summary>
    public static AdapterSelection Resolve(MonitoringSettings settings, IReadOnlyList<NetworkAdapterInfo> adapters)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(adapters);

        if (!string.IsNullOrWhiteSpace(settings.SelectedAdapterId))
        {
            var saved = adapters.FirstOrDefault(a => string.Equals(a.Id, settings.SelectedAdapterId, StringComparison.OrdinalIgnoreCase));
            if (saved is not null)
            {
                return new AdapterSelection(saved, AdapterSelectionStatus.Saved, $"Monitoring {saved.Name} (saved choice).");
            }

            var automatic = NetworkStateMapper.ChooseDefault(adapters);
            var name = settings.SelectedAdapterName ?? settings.SelectedAdapterId;
            return new AdapterSelection(automatic, AdapterSelectionStatus.SavedAdapterMissing,
                automatic is null
                    ? $"The saved adapter \"{name}\" is not present and no other adapter is usable."
                    : $"The saved adapter \"{name}\" is not present. Temporarily monitoring {automatic.Name}; your saved choice is kept.");
        }

        var chosen = NetworkStateMapper.ChooseDefault(adapters);
        return chosen is null
            ? new AdapterSelection(null, AdapterSelectionStatus.NoAdapter, "No usable network adapter found.")
            : new AdapterSelection(chosen, AdapterSelectionStatus.Automatic, $"Monitoring {chosen.Name} (automatic choice).");
    }
}

/// <summary>What a settings change requires, from least to most disruptive.</summary>
public enum SettingsImpact
{
    None,

    /// <summary>Only the display changes (chart history, alerts, public IP option).</summary>
    DisplayOnly,

    /// <summary>Only the interpretation changes (thresholds): recreate the diagnostic engine, keep measuring.</summary>
    DiagnosticsOnly,

    /// <summary>What is measured changes (targets, intervals, timeout, probes, window): controlled restart with new contexts.</summary>
    RestartMonitoring,

    /// <summary>Another adapter: switch the network source, then restart.</summary>
    ChangeAdapter,
}

/// <summary>One changed setting.</summary>
/// <param name="Name">Display name of the setting.</param>
/// <param name="OldValue">Previous value, as text.</param>
/// <param name="NewValue">New value, as text.</param>
/// <param name="Impact">What applying it requires.</param>
public sealed record SettingChange(string Name, string OldValue, string NewValue, SettingsImpact Impact);

/// <summary>Result of <see cref="SettingsChanges.ApplyAsync"/>.</summary>
/// <param name="Changes">What changed.</param>
/// <param name="Impact">Overall impact.</param>
/// <param name="MonitoringRestarted">True when the engine was restarted (new session, new contexts, fresh statistics).</param>
public sealed record SettingsApplyResult(IReadOnlyList<SettingChange> Changes, SettingsImpact Impact, bool MonitoringRestarted)
{
    /// <summary>The caller must create a new DiagnosticEngine from the new settings.</summary>
    public bool DiagnosticsChanged => Changes.Any(c => c.Impact == SettingsImpact.DiagnosticsOnly);
}

/// <summary>Compares settings and applies changes in a controlled way. UI-independent.</summary>
public static class SettingsChanges
{
    public static IReadOnlyList<SettingChange> Compare(MonitoringSettings before, MonitoringSettings after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var changes = new List<SettingChange>();

        void Check<T>(string name, T a, T b, SettingsImpact impact, Func<T, string>? format = null)
        {
            if (!EqualityComparer<T>.Default.Equals(a, b))
            {
                format ??= v => v is null ? "(none)" : v.ToString() ?? "(none)";
                changes.Add(new SettingChange(name, format(a), format(b), impact));
            }
        }

        static string Ms(TimeSpan t) => t.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms";
        static string Seconds(TimeSpan t) => t.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + " s";
        static string OnOff(bool v) => v ? "on" : "off";

        Check("Network adapter", before.SelectedAdapterId, after.SelectedAdapterId, SettingsImpact.ChangeAdapter,
            _ => after.SelectedAdapterName ?? after.SelectedAdapterId ?? "automatic");
        Check("Gateway target", before.GatewayTargetOverride, after.GatewayTargetOverride, SettingsImpact.RestartMonitoring, v => v ?? "default gateway");
        Check("Internet target", before.InternetTarget, after.InternetTarget, SettingsImpact.RestartMonitoring);
        Check("DNS server", before.DnsServerOverride, after.DnsServerOverride, SettingsImpact.RestartMonitoring, v => v ?? "adapter DNS");
        Check("DNS query name", before.DnsQueryHostname, after.DnsQueryHostname, SettingsImpact.RestartMonitoring);
        Check("ICMP interval", before.IcmpInterval, after.IcmpInterval, SettingsImpact.RestartMonitoring, Ms);
        Check("DNS interval", before.DnsInterval, after.DnsInterval, SettingsImpact.RestartMonitoring, Ms);
        Check("Probe timeout", before.ProbeTimeout, after.ProbeTimeout, SettingsImpact.RestartMonitoring, Ms);
        Check("Gateway probe", before.GatewayProbeEnabled, after.GatewayProbeEnabled, SettingsImpact.RestartMonitoring, OnOff);
        Check("Internet probe", before.InternetProbeEnabled, after.InternetProbeEnabled, SettingsImpact.RestartMonitoring, OnOff);
        Check("DNS probe", before.DnsProbeEnabled, after.DnsProbeEnabled, SettingsImpact.RestartMonitoring, OnOff);
        Check("Statistics window", before.StatisticsWindow, after.StatisticsWindow, SettingsImpact.RestartMonitoring, Seconds);
        Check("Failure threshold", before.ConsecutiveFailureThreshold, after.ConsecutiveFailureThreshold, SettingsImpact.DiagnosticsOnly);
        Check("Degraded threshold", before.DegradedFailurePercent, after.DegradedFailurePercent, SettingsImpact.DiagnosticsOnly,
            v => v.ToString("0.0", CultureInfo.InvariantCulture) + " %");
        Check("Degraded minimum samples", before.DegradedMinimumSamples, after.DegradedMinimumSamples, SettingsImpact.DiagnosticsOnly);
        Check("Chart history", before.ChartHistory, after.ChartHistory, SettingsImpact.DisplayOnly, Seconds);
        Check("Audible alert", before.AudibleAlertEnabled, after.AudibleAlertEnabled, SettingsImpact.DisplayOnly, OnOff);
        Check("Public IP lookup", before.PublicIpLookupEnabled, after.PublicIpLookupEnabled, SettingsImpact.DisplayOnly, OnOff);
        return changes;
    }

    public static SettingsImpact OverallImpact(IEnumerable<SettingChange> changes) =>
        changes.Select(c => c.Impact).DefaultIfEmpty(SettingsImpact.None).Max();

    /// <summary>
    /// Applies new settings:
    /// adapter change → <paramref name="selectAdapter"/>; anything affecting measurements while monitoring →
    /// controlled restart (new session, new contexts: statistics are never mixed). Logs one "Settings changed" line.
    /// </summary>
    public static async Task<SettingsApplyResult> ApplyAsync(
        MonitoringEngine engine,
        MonitoringSettings before,
        MonitoringSettings after,
        Action<string?>? selectAdapter = null,
        EventLogService? log = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var changes = Compare(before, after);
        var impact = OverallImpact(changes);
        if (impact == SettingsImpact.None)
        {
            return new SettingsApplyResult(changes, impact, false);
        }

        log?.RecordSettingsChanged(string.Join(", ", changes.Select(c => $"{c.Name} {c.OldValue} → {c.NewValue}")));

        if (impact == SettingsImpact.ChangeAdapter)
        {
            selectAdapter?.Invoke(after.SelectedAdapterId);
        }

        var restarted = false;
        if (impact >= SettingsImpact.RestartMonitoring && engine.State == MonitoringState.Running)
        {
            restarted = await engine.RestartAsync(after, cancellationToken).ConfigureAwait(false);
        }

        return new SettingsApplyResult(changes, impact, restarted);
    }
}
