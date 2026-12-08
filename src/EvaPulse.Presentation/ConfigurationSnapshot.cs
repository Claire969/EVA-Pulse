using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using EvaPulse.Core.Configuration;
using EvaPulse.Core.Settings;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation;

/// <summary>A configuration file read and validated, ready for preview and confirmation.</summary>
/// <param name="Settings">Monitoring settings (targets, intervals, probes, display, diagnostics…).</param>
/// <param name="Workspace">Workspace layout and module preferences, with instance identities and placements.</param>
/// <param name="Desktop">Pulse Dock / Workspace visibility and start-up options.</param>
/// <param name="CreatedUtc">When the file was saved, if stated.</param>
/// <param name="Warnings">Values that were ignored (defaults used instead).</param>
public sealed record ParsedConfiguration(MonitoringSettings Settings, WorkspaceLayout Workspace, DesktopLayout Desktop, DateTimeOffset? CreatedUtc, IReadOnlyList<string> Warnings)
{
    /// <summary>Instruments that were open in the saved session (reopened only on explicit request).</summary>
    public int OpenInstruments => (Workspace.AccessPointVisible ? 1 : 0) + Workspace.IpInstances.Count;

    /// <summary>Preview shown before anything is replaced.</summary>
    public string Preview()
    {
        var created = CreatedUtc is { } c ? c.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "unknown date";
        var lines = new List<string>
        {
            $"Configuration saved on {created}.",
            string.Create(CultureInfo.InvariantCulture, $"Monitoring: internet target {Settings.InternetTarget}, ping every {Settings.IcmpInterval.TotalMilliseconds:0} ms, DNS every {Settings.DnsInterval.TotalMilliseconds:0} ms."),
            string.Create(CultureInfo.InvariantCulture, $"Access Point: {(Workspace.AccessPointStyle == SignalStyle.Gauge ? "gauge" : "bar")}, Wi-Fi read every {Workspace.AccessPointRefreshSeconds} s, sound {(Workspace.AccessPointSound ? "on" : "off")}."),
            string.Create(CultureInfo.InvariantCulture, $"IP Configuration: {Workspace.IpInstances.Count + Workspace.ClosedIpInstances.Count} remembered interface placement(s)."),
            $"Start-up: {(Desktop.StartWithWorkspace ? "with" : "without")} Pulse Workspace; restore previous session {(Desktop.RestoreSession ? "on" : "off")}; restore saved layout {(Desktop.RestoreLayout ? "on" : "off")}.",
            "Access point names, IP profiles and DHCP history are not part of this file and are kept as they are.",
            "Nothing is applied to Windows network settings and no network test is started.",
        };
        if (Warnings.Count > 0)
        {
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"{Warnings.Count} value(s) in the file were invalid and will use defaults."));
        }

        return string.Join(Environment.NewLine, lines);
    }
}

/// <summary>
/// Phase 6.2.2 — portable EVA Pulse application configuration: monitoring settings, workspace layout (module
/// preferences, instance identities and placements, session) and desktop options, as one versioned JSON file.
/// Excluded on purpose: access point names and IP profiles (kept as they are), DHCP history, event log, statistics,
/// public IP results — no live diagnostic history and no secret.
/// </summary>
public static class ConfigurationSnapshot
{
    public const string Format = "EvaPulse.Configuration";

    public const int FormatVersion = 1;

    /// <summary>Configuration files are small; anything larger is refused before parsing.</summary>
    public const int MaximumLength = 512 * 1024;

    public static string Create(MonitoringSettings settings, WorkspaceLayout workspace, DesktopLayout desktop, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(desktop);
        var root = new JsonObject
        {
            ["format"] = Format,
            ["formatVersion"] = FormatVersion,
            ["createdUtc"] = nowUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["monitoring"] = JsonNode.Parse(SettingsJson.Write(settings)),
            ["workspace"] = workspace.ToJson(),
            ["desktop"] = desktop.ToJson(),
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Reads and validates a configuration file. Never throws for bad content: returns a clear error instead.</summary>
    public static bool TryParse(string? text, out ParsedConfiguration? configuration, out string error)
    {
        configuration = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "The file is empty.";
            return false;
        }

        if (text.Length > MaximumLength)
        {
            error = "The file is too large to be an EVA Pulse configuration.";
            return false;
        }

        JsonObject root;
        try
        {
            if (JsonNode.Parse(text) is not JsonObject parsed)
            {
                error = "The file does not contain a JSON object.";
                return false;
            }

            root = parsed;
        }
        catch (JsonException)
        {
            error = "The file is damaged (not valid JSON).";
            return false;
        }

        if (root["format"] is not JsonValue f || !f.TryGetValue(out string? format) || format != Format)
        {
            error = "This is not an EVA Pulse configuration file (missing or unknown \"format\").";
            return false;
        }

        if (root["formatVersion"] is not JsonValue v || !v.TryGetValue(out int version) || version < 1)
        {
            error = "The configuration file has no valid \"formatVersion\".";
            return false;
        }

        if (version > FormatVersion)
        {
            error = $"This configuration was saved by a newer EVA Pulse (format {version}); this version reads format {FormatVersion}.";
            return false;
        }

        if (root["monitoring"] is not JsonObject monitoring)
        {
            error = "The configuration file has no monitoring settings.";
            return false;
        }

        SettingsDocument document;
        try
        {
            document = SettingsJson.Read(monitoring.ToJsonString());
        }
        catch (JsonException ex)
        {
            error = "The monitoring settings in the file are not valid: " + ex.Message;
            return false;
        }

        if (document.SchemaVersion > SettingsJson.CurrentSchemaVersion)
        {
            error = $"The monitoring settings were saved by a newer EVA Pulse (format {document.SchemaVersion}).";
            return false;
        }

        var invalid = document.Settings.Validate();
        if (invalid.Count > 0)
        {
            error = "The monitoring settings in the file are not valid: " + string.Join(" ", invalid);
            return false;
        }

        var warnings = new List<string>(document.Warnings);
        var workspace = WorkspaceLayout.FromJson(root["workspace"], warnings);
        var desktop = DesktopLayout.FromJson(root["desktop"], warnings);
        DateTimeOffset? created = root["createdUtc"] is JsonValue c && c.TryGetValue(out string? stamp)
                                  && DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at
            : null;
        configuration = new ParsedConfiguration(document.Settings, workspace, desktop, created, warnings);
        return true;
    }
}
