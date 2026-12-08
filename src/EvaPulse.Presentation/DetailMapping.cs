using System.Globalization;
using System.Net;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Events;
using EvaPulse.Core.Models;

namespace EvaPulse.Presentation;

/// <summary>One label / value line in the IP or Wi-Fi section.</summary>
/// <param name="Label">e.g. "RSSI".</param>
/// <param name="Value">Displayed value ("—" when unavailable).</param>
/// <param name="Kind">Provenance: measured, estimated or unavailable.</param>
/// <param name="Note">Tooltip (why unavailable, how estimated, binding limitation).</param>
public sealed record DetailRow(string Label, string Value, ReadingSource Kind = ReadingSource.Measured, string? Note = null)
{
    public string Badge => Kind switch
    {
        ReadingSource.Estimated => "estimated",
        ReadingSource.Simulated => "simulated",
        ReadingSource.Configured => "configured",
        _ => string.Empty,
    };

    public bool IsUnavailable => Kind == ReadingSource.Unavailable;
}

/// <summary>One line of the visible event log.</summary>
/// <param name="Time">Local time of the first occurrence.</param>
/// <param name="Severity">Information, Success, Warning or Error.</param>
/// <param name="Kind">Colour.</param>
/// <param name="Message">Text.</param>
/// <param name="Repeat">"×3, last 11:27:19" when grouped; empty otherwise.</param>
public sealed record EventLogLine(string Time, string Severity, StatusKind Kind, string Message, string Repeat);

/// <summary>Adapter entry in the selector.</summary>
/// <param name="Info">Adapter.</param>
/// <param name="Display">"Wi-Fi — Intel(R) Wi-Fi 6E AX211 (Up)".</param>
public sealed record AdapterItem(NetworkAdapterInfo Info, string Display)
{
    public static AdapterItem From(NetworkAdapterInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        var state = info.IsUp ? "Up" : "Down";
        var route = info.IsDefaultRouteInterface ? ", default route" : string.Empty;
        return new AdapterItem(info, $"{info.Name} — {info.Description} ({state}{route})");
    }

    /// <summary>Phase 6.2.2-a3: interface icon (see <see cref="IpConfig.AdapterIcons"/>).</summary>
    public string IconKey => IpConfig.AdapterIcons.IconKey(IpConfig.AdapterIcons.Classify(Info));

    /// <summary>Phase 6.2.2-a3: accessible interface type ("Ethernet", "Wi-Fi", "VPN / tunnel"…).</summary>
    public string TypeLabel => IpConfig.AdapterIcons.TypeLabel(IpConfig.AdapterIcons.Classify(Info));

    public override string ToString() => Display;
}

/// <summary>Builds the IP, Wi-Fi and log lines. Pure.</summary>
public static class DetailMapper
{
    public static IReadOnlyList<DetailRow> AdapterAndIp(NetworkAdapterInfo? adapter, IpConfiguration? ip, PublicIpResult? publicIp, bool publicIpEnabled)
    {
        var rows = new List<DetailRow>();
        if (adapter is null)
        {
            rows.Add(new DetailRow("Adapter", Format.None, ReadingSource.Unavailable, "No adapter selected"));
            return rows;
        }

        rows.Add(new DetailRow("Type", adapter.Kind switch { AdapterKind.WiFi => "Wi-Fi", AdapterKind.Ethernet => "Ethernet", _ => "Other" }));
        rows.Add(new DetailRow("Status", adapter.IsUp ? "Up" : "Down"));
        rows.Add(Optional("MAC address", adapter.MacAddress));
        rows.Add(adapter.LinkSpeedBitsPerSecond is null
            ? new DetailRow("Link speed", Format.None, ReadingSource.Unavailable, "Not reported by Windows")
            : new DetailRow("Link speed", Format.LinkSpeed(adapter.LinkSpeedBitsPerSecond)));

        if (ip is null)
        {
            rows.Add(new DetailRow("IPv4", Format.None, ReadingSource.Unavailable, "IP configuration not available"));
            return rows;
        }

        rows.Add(ip.IPv4Addresses.Count == 0
            ? new DetailRow("IPv4", Format.None, ReadingSource.Unavailable, "No IPv4 address")
            : new DetailRow("IPv4", string.Join(", ", ip.IPv4Addresses.Select(a =>
                $"{a.Address}/{a.PrefixLength}{(a.IsAutomaticPrivate ? " (self-assigned)" : string.Empty)}"))));
        if (ip.IPv4Addresses.FirstOrDefault()?.SubnetMask is { } mask)
        {
            rows.Add(new DetailRow("Subnet mask", mask.ToString()));
        }

        rows.Add(ip.IPv6Addresses.Count == 0
            ? new DetailRow("IPv6", Format.None, ReadingSource.Unavailable, "No IPv6 address")
            : new DetailRow("IPv6", string.Join("\n", ip.IPv6Addresses.Select(a =>
                $"{a.Address}/{a.PrefixLength}{(a.IsIPv6LinkLocal ? " (link-local)" : string.Empty)}"))));
        rows.Add(ListRow("Gateway", ip.Gateways, "No default gateway"));
        rows.Add(ListRow("DNS servers", ip.DnsServers, "No DNS server"));
        rows.Add(ip.DhcpEnabled is { } dhcp
            ? new DetailRow("DHCP", dhcp ? "Enabled" : "Disabled (static)")
            : new DetailRow("DHCP", Format.None, ReadingSource.Unavailable, "Not reported by Windows"));
        if (ip.DhcpServers.Count > 0)
        {
            rows.Add(ListRow("DHCP server", ip.DhcpServers, string.Empty));
        }

        if (!publicIpEnabled)
        {
            rows.Add(new DetailRow("Public IP", "Off", ReadingSource.Unavailable, "Public IP lookup is disabled in Settings (no request is made)."));
        }
        else if (publicIp is null)
        {
            rows.Add(new DetailRow("Public IP", "Looking up…", ReadingSource.Unavailable, "HTTPS request to api.ipify.org"));
        }
        else
        {
            rows.Add(publicIp.Address.HasValue && publicIp.Address.Value is { } address
                ? new DetailRow("Public IP", address.ToString(), ReadingSource.Measured, publicIp.Note)
                : new DetailRow("Public IP", Format.None, ReadingSource.Unavailable, $"{publicIp.Address.Note} {publicIp.Note}".Trim()));
        }

        return rows;
    }

    public static IReadOnlyList<DetailRow> Wifi(WifiInfo? wifi)
    {
        if (wifi is null)
        {
            return [new DetailRow("Wi-Fi", "Reading…", ReadingSource.Unavailable)];
        }

        if (wifi.Status != WifiStatus.Connected)
        {
            return [new DetailRow("Wi-Fi", wifi.Status switch
            {
                WifiStatus.NotConnected => "Not connected",
                WifiStatus.AccessDenied => "Hidden by Windows privacy settings",
                WifiStatus.ServiceUnavailable => "WLAN service unavailable",
                WifiStatus.NotWireless => "Not a Wi-Fi adapter",
                _ => "Unavailable",
            }, ReadingSource.Unavailable, wifi.Message)];
        }

        var c = CultureInfo.InvariantCulture;
        return
        [
            Row("SSID", wifi.Ssid, v => v),
            Row("BSSID", wifi.Bssid, v => v),
            Row("Signal", wifi.SignalQualityPercent, v => v.ToString(c) + " %"),
            Row("RSSI", wifi.RssiDbm, v => v.ToString(c) + " dBm"),
            Row("Channel", wifi.Channel, v => v.ToString(c)),
            Row("Band", wifi.Band, WifiFacts.BandName),
            Row("Frequency", wifi.FrequencyMHz, v => v.ToString("0", c) + " MHz"),
            Row("Standard", wifi.Standard, v => v),
            Row("TX rate", wifi.TxRateMbps, v => Format.Rate(v)),
            Row("RX rate", wifi.RxRateMbps, v => Format.Rate(v)),
        ];
    }

    public static EventLogLine LogLine(EventLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var kind = entry.Severity switch
        {
            Severity.Success => StatusKind.Good,
            Severity.Warning => StatusKind.Warning,
            Severity.Error => StatusKind.Error,
            _ => StatusKind.Neutral,
        };
        var repeat = entry.Count > 1 ? $"×{entry.Count}, last {Format.LocalTime(entry.LastOccurrenceUtc)}" : string.Empty;
        return new EventLogLine(Format.LocalTime(entry.FirstOccurrenceUtc), entry.Severity.ToString(), kind, entry.Message, repeat);
    }

    /// <summary>Short Wi-Fi summary for the tray: "EVA-NET, 5 GHz ch 36, 89 %".</summary>
    public static string? WifiSummary(WifiInfo? wifi)
    {
        if (wifi is not { Status: WifiStatus.Connected })
        {
            return null;
        }

        var parts = new List<string>();
        if (wifi.Ssid.HasValue && wifi.Ssid.Value is { } ssid)
        {
            parts.Add(ssid);
        }

        if (wifi.Band.HasValue)
        {
            parts.Add(WifiFacts.BandName(wifi.Band.Value) + (wifi.Channel.HasValue ? $" ch {wifi.Channel.Value}" : string.Empty));
        }

        if (wifi.SignalQualityPercent.HasValue)
        {
            parts.Add($"{wifi.SignalQualityPercent.Value} %");
        }

        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    private static DetailRow Row<T>(string label, Reading<T> reading, Func<T, string> format)
    {
        var view = Format.ReadingOf(reading, format);
        return new DetailRow(label, view.Text, view.Kind, view.Note);
    }

    private static DetailRow Optional(string label, string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? new DetailRow(label, Format.None, ReadingSource.Unavailable, "Not reported by Windows")
            : new DetailRow(label, value);

    private static DetailRow ListRow(string label, IReadOnlyList<IPAddress> addresses, string missing) =>
        addresses.Count == 0
            ? new DetailRow(label, Format.None, ReadingSource.Unavailable, missing)
            : new DetailRow(label, string.Join(", ", addresses.Select(a => a.ToString())));
}
