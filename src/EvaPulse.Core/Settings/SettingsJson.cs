using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using EvaPulse.Core.Configuration;

namespace EvaPulse.Core.Settings;

/// <summary>Result of reading a settings document.</summary>
/// <param name="Settings">Valid settings: every unreadable or invalid field replaced by its default.</param>
/// <param name="SchemaVersion">Version found in the file (0 when absent).</param>
/// <param name="Warnings">One plain-English line per field that was ignored.</param>
/// <param name="Root">The JSON object after migration, kept so unknown fields survive the next save.</param>
public sealed record SettingsDocument(MonitoringSettings Settings, int SchemaVersion, IReadOnlyList<string> Warnings, JsonObject Root);

/// <summary>
/// Versioned JSON format of the settings, readable and editable by hand:
/// <code>
/// {
///   "schemaVersion": 1,
///   "adapter":     { "id": "{GUID}", "name": "Wi-Fi" },
///   "targets":     { "gatewayOverride": null, "internet": "1.1.1.1", "dnsServerOverride": null, "dnsQueryName": "example.com" },
///   "intervals":   { "icmpMs": 200, "dnsMs": 1000, "timeoutMs": 1000 },
///   "probes":      { "gateway": true, "internet": true, "dns": true },
///   "display":     { "chartHistorySeconds": 60 },
///   "diagnostics": { "statisticsWindowSeconds": 60, "consecutiveFailureThreshold": 3, "degradedFailurePercent": 5.0, "degradedMinimumSamples": 20 },
///   "alerts":      { "audible": false },
///   "publicIp":    { "enabled": false }
/// }
/// </code>
/// Reading is field by field: one bad value never discards the others.
/// </summary>
public static class SettingsJson
{
    /// <summary>Version written by this build.</summary>
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>
    /// Migrations, applied in order to bring an older document to <see cref="CurrentSchemaVersion"/>.
    /// Version 0 = a document without "schemaVersion" (pre-release drafts); its fields are the v1 fields.
    /// </summary>
    private static readonly IReadOnlyDictionary<int, Action<JsonObject>> Migrations = new Dictionary<int, Action<JsonObject>>
    {
        [0] = root => root["schemaVersion"] = 1,
    };

    /// <summary>Parses a document. Throws <see cref="JsonException"/> when it is not a JSON object.</summary>
    public static SettingsDocument Read(string json)
    {
        var node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip })
            ?? throw new JsonException("The settings file is empty.");
        if (node is not JsonObject root)
        {
            throw new JsonException("The settings file does not contain a JSON object.");
        }

        var version = 0;
        if (root["schemaVersion"] is JsonValue v)
        {
            if (!v.TryGetValue(out version) || version < 0)
            {
                throw new JsonException("\"schemaVersion\" is not a valid number.");
            }
        }

        var foundVersion = version;
        while (version < CurrentSchemaVersion && Migrations.TryGetValue(version, out var migrate))
        {
            migrate(root);
            version++;
        }

        var warnings = new List<string>();
        var settings = Apply(root, warnings);
        return new SettingsDocument(settings, foundVersion, warnings, root);
    }

    /// <summary>
    /// Writes settings as JSON. When <paramref name="preserve"/> is given (the document previously
    /// loaded), fields this version does not know are kept.
    /// </summary>
    public static string Write(MonitoringSettings settings, JsonObject? preserve = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var root = preserve?.DeepClone() as JsonObject ?? new JsonObject();

        root["schemaVersion"] = CurrentSchemaVersion;
        Section(root, "adapter")["id"] = settings.SelectedAdapterId;
        Section(root, "adapter")["name"] = settings.SelectedAdapterName;

        var targets = Section(root, "targets");
        targets["gatewayOverride"] = settings.GatewayTargetOverride;
        targets["internet"] = settings.InternetTarget;
        targets["dnsServerOverride"] = settings.DnsServerOverride;
        targets["dnsQueryName"] = settings.DnsQueryHostname;

        var intervals = Section(root, "intervals");
        intervals["icmpMs"] = (int)settings.IcmpInterval.TotalMilliseconds;
        intervals["dnsMs"] = (int)settings.DnsInterval.TotalMilliseconds;
        intervals["timeoutMs"] = (int)settings.ProbeTimeout.TotalMilliseconds;

        var probes = Section(root, "probes");
        probes["gateway"] = settings.GatewayProbeEnabled;
        probes["internet"] = settings.InternetProbeEnabled;
        probes["dns"] = settings.DnsProbeEnabled;

        Section(root, "display")["chartHistorySeconds"] = (int)settings.ChartHistory.TotalSeconds;

        var diagnostics = Section(root, "diagnostics");
        diagnostics["statisticsWindowSeconds"] = (int)settings.StatisticsWindow.TotalSeconds;
        diagnostics["consecutiveFailureThreshold"] = settings.ConsecutiveFailureThreshold;
        diagnostics["degradedFailurePercent"] = settings.DegradedFailurePercent;
        diagnostics["degradedMinimumSamples"] = settings.DegradedMinimumSamples;

        Section(root, "alerts")["audible"] = settings.AudibleAlertEnabled;
        Section(root, "publicIp")["enabled"] = settings.PublicIpLookupEnabled;

        return root.ToJsonString(Indented);
    }

    /// <summary>Builds settings from defaults, accepting each field only if the result stays valid.</summary>
    private static MonitoringSettings Apply(JsonObject root, List<string> warnings)
    {
        var s = new MonitoringSettings();

        s = Text(root, "adapter.id", s, (x, v) => x with { SelectedAdapterId = v }, nullable: true, warnings);
        s = Text(root, "adapter.name", s, (x, v) => x with { SelectedAdapterName = v }, nullable: true, warnings);
        s = Text(root, "targets.gatewayOverride", s, (x, v) => x with { GatewayTargetOverride = v }, nullable: true, warnings);
        s = Text(root, "targets.internet", s, (x, v) => x with { InternetTarget = v! }, nullable: false, warnings);
        s = Text(root, "targets.dnsServerOverride", s, (x, v) => x with { DnsServerOverride = v }, nullable: true, warnings);
        s = Text(root, "targets.dnsQueryName", s, (x, v) => x with { DnsQueryHostname = v! }, nullable: false, warnings);

        s = Number<int>(root, "intervals.icmpMs", s, (x, v) => x with { IcmpInterval = TimeSpan.FromMilliseconds(v) }, warnings);
        s = Number<int>(root, "intervals.dnsMs", s, (x, v) => x with { DnsInterval = TimeSpan.FromMilliseconds(v) }, warnings);
        s = Number<int>(root, "intervals.timeoutMs", s, (x, v) => x with { ProbeTimeout = TimeSpan.FromMilliseconds(v) }, warnings);

        s = Flag(root, "probes.gateway", s, (x, v) => x with { GatewayProbeEnabled = v }, warnings);
        s = Flag(root, "probes.internet", s, (x, v) => x with { InternetProbeEnabled = v }, warnings);
        s = Flag(root, "probes.dns", s, (x, v) => x with { DnsProbeEnabled = v }, warnings);

        s = Number<int>(root, "display.chartHistorySeconds", s, (x, v) => x with { ChartHistory = TimeSpan.FromSeconds(v) }, warnings);

        s = Number<int>(root, "diagnostics.statisticsWindowSeconds", s, (x, v) => x with { StatisticsWindow = TimeSpan.FromSeconds(v) }, warnings);
        s = Number<int>(root, "diagnostics.consecutiveFailureThreshold", s, (x, v) => x with { ConsecutiveFailureThreshold = v }, warnings);
        s = Number<double>(root, "diagnostics.degradedFailurePercent", s, (x, v) => x with { DegradedFailurePercent = v }, warnings);
        s = Number<int>(root, "diagnostics.degradedMinimumSamples", s, (x, v) => x with { DegradedMinimumSamples = v }, warnings);

        s = Flag(root, "alerts.audible", s, (x, v) => x with { AudibleAlertEnabled = v }, warnings);
        s = Flag(root, "publicIp.enabled", s, (x, v) => x with { PublicIpLookupEnabled = v }, warnings);

        return s;
    }

    private static MonitoringSettings Text(
        JsonObject root, string path, MonitoringSettings current,
        Func<MonitoringSettings, string?, MonitoringSettings> set, bool nullable, List<string> warnings)
    {
        if (!TryFind(root, path, out var node))
        {
            return current;
        }

        if (node is null)
        {
            if (nullable)
            {
                return set(current, null);
            }

            warnings.Add($"\"{path}\" cannot be empty: default used.");
            return current;
        }

        if (node is not JsonValue value || !value.TryGetValue(out string? text))
        {
            warnings.Add($"\"{path}\" must be text: default used.");
            return current;
        }

        var trimmed = string.IsNullOrWhiteSpace(text) && nullable ? null : text.Trim();
        return Accept(path, current, set(current, trimmed), text, warnings);
    }

    private static MonitoringSettings Number<T>(
        JsonObject root, string path, MonitoringSettings current,
        Func<MonitoringSettings, T, MonitoringSettings> set, List<string> warnings)
        where T : struct, IConvertible
    {
        if (!TryFind(root, path, out var node))
        {
            return current;
        }

        if (node is not JsonValue value || !value.TryGetValue(out T number))
        {
            warnings.Add($"\"{path}\" must be a number: default used.");
            return current;
        }

        return Accept(path, current, set(current, number), Convert.ToString(number, CultureInfo.InvariantCulture), warnings);
    }

    private static MonitoringSettings Flag(
        JsonObject root, string path, MonitoringSettings current,
        Func<MonitoringSettings, bool, MonitoringSettings> set, List<string> warnings)
    {
        if (!TryFind(root, path, out var node))
        {
            return current;
        }

        if (node is not JsonValue value || !value.TryGetValue(out bool flag))
        {
            warnings.Add($"\"{path}\" must be true or false: default used.");
            return current;
        }

        return set(current, flag);
    }

    /// <summary>Keeps the new value only if the settings remain valid; otherwise reports and keeps the default.</summary>
    private static MonitoringSettings Accept(string path, MonitoringSettings current, MonitoringSettings candidate, string? shown, List<string> warnings)
    {
        var errors = candidate.Validate();
        if (errors.Count == 0)
        {
            return candidate;
        }

        warnings.Add($"\"{path}\" = {shown} is not allowed ({errors[0]}): default used.");
        return current;
    }

    /// <summary>Finds "a.b" in the document. False when absent; <paramref name="node"/> is null for an explicit JSON null.</summary>
    private static bool TryFind(JsonObject root, string path, out JsonNode? node)
    {
        node = null;
        JsonObject current = root;
        var parts = path.Split('.');
        for (var i = 0; i < parts.Length; i++)
        {
            if (!current.TryGetPropertyValue(parts[i], out var child))
            {
                return false;
            }

            if (i == parts.Length - 1)
            {
                node = child;
                return true;
            }

            if (child is not JsonObject next)
            {
                return false;
            }

            current = next;
        }

        return false;
    }

    private static JsonObject Section(JsonObject root, string name)
    {
        if (root[name] is JsonObject existing)
        {
            return existing;
        }

        var created = new JsonObject();
        root[name] = created;
        return created;
    }
}
