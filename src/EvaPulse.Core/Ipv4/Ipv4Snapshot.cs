using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using EvaPulse.Core.Models;

namespace EvaPulse.Core.Ipv4;

/// <summary>How an interface obtains its IPv4 address, or its DNS servers.</summary>
public enum Ipv4Mode
{
    /// <summary>Windows did not say.</summary>
    Unknown,

    /// <summary>Automatic (DHCP).</summary>
    Automatic,

    /// <summary>Manual (static).</summary>
    Static,
}

/// <summary>A static IPv4 route on the interface that is not the default route (custom route).</summary>
/// <param name="Destination">Destination network.</param>
/// <param name="PrefixLength">Destination prefix length.</param>
/// <param name="NextHop">Next hop; 0.0.0.0 for on-link.</param>
public sealed record Ipv4Route(IPAddress Destination, int PrefixLength, IPAddress NextHop)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Destination}/{PrefixLength} via {NextHop}");
}

/// <summary>
/// DHCP lease data as Windows recorded it for the interface (registry). It can be the lease of a previous connection:
/// it is shown as "last DHCP data", never as the current state unless the interface actually has that address.
/// </summary>
/// <param name="Address">Leased address.</param>
/// <param name="PrefixLength">Prefix of the leased mask.</param>
/// <param name="Gateway">Default gateway from the lease.</param>
/// <param name="DnsServers">DNS servers from the lease.</param>
/// <param name="Server">DHCP server.</param>
/// <param name="ObtainedUtc">When the lease was obtained (as recorded by Windows).</param>
/// <param name="ExpiresUtc">When it expires.</param>
public sealed record DhcpLease(
    IPAddress Address,
    int PrefixLength,
    IPAddress? Gateway,
    IReadOnlyList<IPAddress> DnsServers,
    IPAddress? Server,
    DateTimeOffset? ObtainedUtc,
    DateTimeOffset? ExpiresUtc);

/// <summary>Driver details from the local network class registry key (read-only), when available.</summary>
/// <param name="Provider">Driver provider.</param>
/// <param name="Version">Driver version.</param>
/// <param name="Date">Driver date (as written by the driver package).</param>
/// <param name="ConfiguredVlanId">VLAN ID configured in the adapter driver's advanced properties, when the driver exposes one. This is a local setting, not the switch port's VLAN.</param>
public sealed record AdapterDriverInfo(string? Provider, string? Version, string? Date, int? ConfiguredVlanId);

/// <summary>
/// Everything about an interface's IPv4 configuration that a change could affect, read before any write so that it
/// can be compared (revalidation at apply time), shown (before / after) and restored (rollback).
/// IPv6 is reported for information only; it is never changed.
/// </summary>
public sealed record Ipv4Snapshot
{
    /// <summary>Stable interface identity (Windows interface GUID "{…}").</summary>
    public required string AdapterId { get; init; }

    public string AdapterName { get; init; } = string.Empty;

    public string AdapterDescription { get; init; } = string.Empty;

    /// <summary>Interface index at the time of reading (can change; never used as identity).</summary>
    public int? InterfaceIndex { get; init; }

    public bool IsUp { get; init; }

    /// <summary>Address mode (DHCP or static).</summary>
    public Ipv4Mode AddressMode { get; init; }

    /// <summary>DNS mode: static when servers are configured manually, automatic otherwise.</summary>
    public Ipv4Mode DnsMode { get; init; }

    /// <summary>IPv4 addresses currently on the interface (DHCP lease, static or self-assigned).</summary>
    public IReadOnlyList<IpAddressInfo> Addresses { get; init; } = [];

    /// <summary>IPv4 default gateways.</summary>
    public IReadOnlyList<IPAddress> Gateways { get; init; } = [];

    /// <summary>Manual gateway metric, when one is configured (null: automatic).</summary>
    public int? GatewayMetric { get; init; }

    /// <summary>IPv4 DNS servers in use, in order.</summary>
    public IReadOnlyList<IPAddress> DnsServers { get; init; } = [];

    /// <summary>Manually configured IPv4 DNS servers (empty when automatic).</summary>
    public IReadOnlyList<IPAddress> StaticDnsServers { get; init; } = [];

    /// <summary>DHCP server of the current lease, when known.</summary>
    public IPAddress? DhcpServer { get; init; }

    /// <summary>Static IPv4 routes other than the default route (protocol "network management", prefix &gt; 0).</summary>
    public IReadOnlyList<Ipv4Route> CustomRoutes { get; init; } = [];

    /// <summary>IPv6 addresses (information only: never changed).</summary>
    public IReadOnlyList<IpAddressInfo> IPv6Addresses { get; init; } = [];

    /// <summary>True when the route table could be read (false: custom routes unknown).</summary>
    public bool RoutesKnown { get; init; } = true;

    /// <summary>DHCP data recorded by Windows for this interface (possibly from an earlier connection). Not part of the fingerprint.</summary>
    public DhcpLease? RecordedLease { get; init; }

    public string? MacAddress { get; init; }

    public long? LinkSpeedBitsPerSecond { get; init; }

    public AdapterDriverInfo? Driver { get; init; }

    /// <summary>Main usable address: the first one that is not self-assigned (169.254/16).</summary>
    public IpAddressInfo? PrimaryAddress => Addresses.FirstOrDefault(a => !a.IsAutomaticPrivate);

    /// <summary>First IPv4 default gateway.</summary>
    public IPAddress? Gateway => Gateways.FirstOrDefault();

    /// <summary>
    /// Canonical text of the parts a change depends on. The helper compares it with the value the user saw:
    /// any difference means the configuration changed meanwhile and nothing is written.
    /// </summary>
    public string Fingerprint()
    {
        var b = new StringBuilder();
        b.Append(AdapterId.ToUpperInvariant()).Append('|')
            .Append(AddressMode).Append('|').Append(DnsMode).Append('|')
            .AppendJoin(',', Addresses.Select(a => a.ToString()).Order(StringComparer.Ordinal)).Append('|')
            .AppendJoin(',', Gateways.Select(g => g.ToString())).Append('|')
            .Append(GatewayMetric?.ToString(CultureInfo.InvariantCulture) ?? "auto").Append('|')
            .AppendJoin(',', StaticDnsServers.Select(d => d.ToString())).Append('|')
            .AppendJoin(',', CustomRoutes.Select(r => r.ToString()).Order(StringComparer.Ordinal));
        return b.ToString();
    }

    /// <summary>
    /// Reasons a change cannot be made (or undone) faithfully. A write is refused while any is present.
    /// </summary>
    public IReadOnlyList<string> Blockers()
    {
        var blockers = new List<string>();
        if (AddressMode == Ipv4Mode.Unknown)
        {
            blockers.Add("Windows did not report whether this interface uses DHCP or a static address.");
        }

        var usable = Addresses.Where(a => !a.IsAutomaticPrivate).ToList();
        if (AddressMode == Ipv4Mode.Static && usable.Count > 1)
        {
            blockers.Add(string.Create(CultureInfo.InvariantCulture,
                $"The interface has {usable.Count} static IPv4 addresses (secondary addresses). EVA Pulse edits a single address and could not restore the others."));
        }

        if (Gateways.Count > 1)
        {
            blockers.Add("The interface has several IPv4 default gateways; EVA Pulse could not restore them all faithfully.");
        }

        if (!RoutesKnown)
        {
            blockers.Add("The route table could not be read, so custom routes cannot be preserved.");
        }
        else if (CustomRoutes.Count > 0)
        {
            blockers.Add($"Custom static routes exist on this interface ({string.Join(", ", CustomRoutes)}). Changing the address could break them; edit them manually.");
        }

        return blockers;
    }

    // ----- JSON (request / result contract and saved "previous configuration") ---------------------------

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["adapterId"] = AdapterId,
            ["adapterName"] = AdapterName,
            ["adapterDescription"] = AdapterDescription,
            ["isUp"] = IsUp,
            ["addressMode"] = ModeName(AddressMode),
            ["dnsMode"] = ModeName(DnsMode),
            ["addresses"] = new JsonArray(Addresses.Select(a => (JsonNode?)JsonValue.Create(a.ToString())).ToArray()),
            ["gateways"] = Strings(Gateways),
            ["dnsServers"] = Strings(DnsServers),
            ["staticDnsServers"] = Strings(StaticDnsServers),
            ["customRoutes"] = new JsonArray(CustomRoutes.Select(r => (JsonNode?)new JsonObject
            {
                ["destination"] = r.Destination.ToString(),
                ["prefixLength"] = r.PrefixLength,
                ["nextHop"] = r.NextHop.ToString(),
            }).ToArray()),
            ["routesKnown"] = RoutesKnown,
            ["ipv6"] = new JsonArray(IPv6Addresses.Select(a => (JsonNode?)JsonValue.Create(a.ToString())).ToArray()),
        };
        if (InterfaceIndex is { } index)
        {
            o["interfaceIndex"] = index;
        }

        if (GatewayMetric is { } metric)
        {
            o["gatewayMetric"] = metric;
        }

        if (DhcpServer is not null)
        {
            o["dhcpServer"] = DhcpServer.ToString();
        }

        return o;
    }

    /// <summary>Reads a snapshot; null when the JSON is not a valid snapshot.</summary>
    /// <param name="node">JSON node.</param>
    public static Ipv4Snapshot? FromJson(JsonNode? node)
    {
        if (node is not JsonObject o || JsonRead.Text(o, "adapterId") is not { Length: > 0 } id)
        {
            return null;
        }

        try
        {
            return new Ipv4Snapshot
            {
                AdapterId = id,
                AdapterName = JsonRead.Text(o, "adapterName") ?? string.Empty,
                AdapterDescription = JsonRead.Text(o, "adapterDescription") ?? string.Empty,
                InterfaceIndex = JsonRead.Int(o, "interfaceIndex"),
                IsUp = JsonRead.Bool(o, "isUp") ?? false,
                AddressMode = ParseMode(JsonRead.Text(o, "addressMode")),
                DnsMode = ParseMode(JsonRead.Text(o, "dnsMode")),
                Addresses = JsonRead.Strings(o, "addresses").Select(ParseCidr).ToArray(),
                Gateways = JsonRead.Strings(o, "gateways").Select(ParseAddress).ToArray(),
                GatewayMetric = JsonRead.Int(o, "gatewayMetric"),
                DnsServers = JsonRead.Strings(o, "dnsServers").Select(ParseAddress).ToArray(),
                StaticDnsServers = JsonRead.Strings(o, "staticDnsServers").Select(ParseAddress).ToArray(),
                DhcpServer = JsonRead.Text(o, "dhcpServer") is { } dhcp ? ParseAddress(dhcp) : null,
                CustomRoutes = (o["customRoutes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(r => new Ipv4Route(
                    ParseAddress(JsonRead.Text(r, "destination")), JsonRead.Int(r, "prefixLength") ?? throw new FormatException("prefixLength"),
                    ParseAddress(JsonRead.Text(r, "nextHop")))).ToArray(),
                RoutesKnown = JsonRead.Bool(o, "routesKnown") ?? false,
                IPv6Addresses = JsonRead.Strings(o, "ipv6").Select(t => IpAddressInfoParse(t, ipv6: true)).ToArray(),
            };
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static string ModeName(Ipv4Mode mode) => mode switch
    {
        Ipv4Mode.Automatic => "automatic",
        Ipv4Mode.Static => "static",
        _ => "unknown",
    };

    public static Ipv4Mode ParseMode(string? text) => text?.ToLowerInvariant() switch
    {
        "automatic" => Ipv4Mode.Automatic,
        "static" => Ipv4Mode.Static,
        _ => Ipv4Mode.Unknown,
    };

    private static JsonArray Strings(IEnumerable<IPAddress> addresses) =>
        new(addresses.Select(a => (JsonNode?)JsonValue.Create(a.ToString())).ToArray());

    private static IPAddress ParseAddress(string? text) =>
        Ipv4Math.TryParseAddress(text, out var a) ? a : throw new FormatException($"Invalid IPv4 address: {text}");

    private static IpAddressInfo ParseCidr(string text) => IpAddressInfoParse(text, ipv6: false);

    private static IpAddressInfo IpAddressInfoParse(string text, bool ipv6)
    {
        var slash = text.LastIndexOf('/');
        if (slash <= 0 || !int.TryParse(text.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var prefix))
        {
            throw new FormatException($"Invalid address/prefix: {text}");
        }

        var addressText = text[..slash];
        if (ipv6)
        {
            return IPAddress.TryParse(addressText, out var v6) && prefix is >= 0 and <= 128
                ? new IpAddressInfo(v6, prefix)
                : throw new FormatException($"Invalid IPv6 address: {text}");
        }

        return prefix is >= 0 and <= 32 ? new IpAddressInfo(ParseAddress(addressText), prefix) : throw new FormatException($"Invalid prefix: {text}");
    }
}

/// <summary>Small tolerant JSON readers shared by the IPv4 contract and profiles.</summary>
internal static class JsonRead
{
    public static string? Text(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    public static int? Int(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue(out int i) ? i : null;

    public static bool? Bool(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue(out bool b) ? b : null;

    public static IEnumerable<string> Strings(JsonObject o, string name) =>
        o[name] is JsonArray a
            ? a.Select<JsonNode?, string>(n => n is JsonValue v && v.TryGetValue(out string? s) && s is not null ? s : throw new FormatException(name))
            : [];
}
