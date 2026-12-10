using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using EvaPulse.Core.Models;
using EvaPulse.Core.Pulse;

namespace EvaPulse.Presentation.Pulsator;

/// <summary>Phase 6.5 — the three default probes of a Pulsator (each one editable).</summary>
public enum PulsatorSlotKind
{
    /// <summary>Green: the selected interface's default gateway (automatic), ICMP.</summary>
    Gateway,

    /// <summary>
    /// Amber: the first usable hop that answers after the gateway towards the Internet target — found by bounded route
    /// discovery (6.5-m2) while monitoring runs, or a manual target. An observed hop, never claimed to be the provider or
    /// a physical neighbour; unavailable when nothing answers (never a fake loss).
    /// </summary>
    Upstream,

    /// <summary>Cyan: 1.1.1.1 (Cloudflare), ICMP.</summary>
    Internet,
}

/// <summary>
/// Phase 6.5 — configuration of one Pulsator probe. <see cref="Target"/> null means automatic (gateway: the gateway of
/// Windows' route from this interface, or its first DNS server for a DNS check; internet: 1.1.1.1; upstream: the first
/// hop observed after the gateway by bounded route discovery, m2).
/// <see cref="ProbeProtocol.IcmpEcho"/> is a ping; <see cref="ProbeProtocol.Dns"/> is a genuine DNS query (service check)
/// sent to the target as resolver — not a ping to a DNS server.
/// </summary>
public sealed record PulsatorSlotConfig
{
    public const string DefaultInternetTarget = "1.1.1.1";
    public const string DefaultQueryName = "example.com";

    public required PulsatorSlotKind Kind { get; init; }

    public required string Label { get; init; }

    /// <summary>
    /// IPv4 address or host name of the target (ping) or resolver (DNS check); null = automatic. m2: a host name is
    /// resolved through the selected interface's own DNS server when monitoring starts or the context changes.
    /// </summary>
    public string? Target { get; init; }

    /// <summary>6.5-m2: alert settings of this probe (off by default).</summary>
    public PulsatorAlertSettings Alerts { get; init; } = PulsatorAlertSettings.Off;

    /// <summary>The manual target is a host name (needs resolution through the interface).</summary>
    public bool IsHostNameTarget => Target is { } t && !IsIpv4(t);

    public ProbeProtocol Protocol { get; init; } = ProbeProtocol.IcmpEcho;

    /// <summary>DNS check only: the name queried.</summary>
    public string DnsQueryName { get; init; } = DefaultQueryName;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan Interval { get; init; }

    /// <summary>Default configuration of a slot (suggested cadences: gateway 200 ms, upstream 1 s, internet 500 ms; DNS 1 s).</summary>
    public static PulsatorSlotConfig Default(PulsatorSlotKind kind) => kind switch
    {
        PulsatorSlotKind.Gateway => new() { Kind = kind, Label = "Gateway", Interval = TimeSpan.FromMilliseconds(200) },
        PulsatorSlotKind.Upstream => new() { Kind = kind, Label = "Upstream", Interval = TimeSpan.FromSeconds(1) },
        _ => new() { Kind = kind, Label = "Internet", Interval = TimeSpan.FromMilliseconds(500) },
    };

    /// <summary>Default cadence for a protocol change (DNS checks: 1 s, never faster than the ICMP default).</summary>
    public static TimeSpan DefaultInterval(PulsatorSlotKind kind, ProbeProtocol protocol) =>
        protocol == ProbeProtocol.Dns ? TimeSpan.FromSeconds(1) : Default(kind).Interval;

    public bool IsAutomaticTarget => Target is null;

    /// <summary>Validates an edit; null when valid, otherwise the reason (English UI text).</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Label) || Label.Length > 40)
        {
            return "The label must have 1 to 40 characters.";
        }

        if (Target is not null && !IsIpv4(Target) && !EvaPulse.Core.Pulse.ProbeTargetText.IsHostName(Target))
        {
            return "The target must be an IPv4 address or a host name (no IPv6 in this version), or empty for automatic.";
        }

        if (Alerts.Validate() is { } alertError)
        {
            return alertError;
        }

        if (Protocol == ProbeProtocol.Dns && (string.IsNullOrWhiteSpace(DnsQueryName) || DnsQueryName.Length > 253 || DnsQueryName.Contains(' ', StringComparison.Ordinal)))
        {
            return "The DNS query name is not valid.";
        }

        if (Timeout < TimeSpan.FromMilliseconds(50) || Timeout > TimeSpan.FromSeconds(10))
        {
            return "The timeout must be between 50 ms and 10 s.";
        }

        if (Interval < PulseCore.MinimumInterval || Interval > TimeSpan.FromMinutes(10))
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"The cadence must be between {PulseCore.MinimumInterval.TotalMilliseconds:0} ms and 10 min.");
        }

        if (Protocol == ProbeProtocol.Dns && Interval < TimeSpan.FromMilliseconds(500))
        {
            return "A DNS check must not run faster than every 500 ms (it loads the resolver).";
        }

        return null;
    }

    internal static bool IsIpv4(string text) => EvaPulse.Core.Pulse.ProbeTargetText.IsIpv4(text);

    public JsonObject ToJson() => new()
    {
        ["kind"] = Kind.ToString(),
        ["label"] = Label,
        ["target"] = Target,
        ["protocol"] = Protocol == ProbeProtocol.Dns ? "dns" : "icmp",
        ["query"] = DnsQueryName,
        ["timeoutMs"] = (int)Timeout.TotalMilliseconds,
        ["intervalMs"] = (int)Interval.TotalMilliseconds,
        ["alerts"] = Alerts.ToJson(),
    };

    /// <summary>Reads a saved slot; anything missing or invalid falls back to the slot's default (never throws).</summary>
    public static PulsatorSlotConfig FromJson(PulsatorSlotKind kind, JsonNode? node)
    {
        var fallback = Default(kind);
        if (node is not JsonObject o)
        {
            return fallback;
        }

        static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue(out string? s) ? s : null;
        static int? Int(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue(out int i) ? i : null;

        var protocol = Text(o, "protocol") == "dns" ? ProbeProtocol.Dns : ProbeProtocol.IcmpEcho;
        var candidate = fallback with
        {
            Label = Text(o, "label") is { Length: > 0 } label ? label.Trim() : fallback.Label,
            Target = Text(o, "target") is { Length: > 0 } target ? target.Trim() : null,
            Protocol = protocol,
            DnsQueryName = Text(o, "query") is { Length: > 0 } query ? query.Trim() : DefaultQueryName,
            Timeout = Int(o, "timeoutMs") is { } t ? TimeSpan.FromMilliseconds(t) : fallback.Timeout,
            Interval = Int(o, "intervalMs") is { } i ? TimeSpan.FromMilliseconds(i) : DefaultInterval(kind, protocol),
            Alerts = PulsatorAlertSettings.FromJson(o["alerts"]), // m2: absent in earlier saves → off
        };
        return candidate.Validate() is null ? candidate : fallback;
    }
}
