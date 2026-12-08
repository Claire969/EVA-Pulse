using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;

namespace EvaPulse.Core.Ipv4;

/// <summary>
/// A requested IPv4 configuration for one interface: address mode (DHCP or static) and DNS mode, kept independent
/// where Windows allows it (DHCP address with manual DNS). IPv6 is never part of a target.
/// </summary>
public sealed record Ipv4Target
{
    public Ipv4Mode AddressMode { get; init; } = Ipv4Mode.Automatic;

    /// <summary>Static address (null in automatic mode, or in an unfinished draft).</summary>
    public IPAddress? Address { get; init; }

    /// <summary>Static prefix length (1–32).</summary>
    public int PrefixLength { get; init; }

    /// <summary>Static default gateway; null for none (isolated equipment).</summary>
    public IPAddress? Gateway { get; init; }

    /// <summary>Manual gateway metric; null keeps Windows' automatic metric.</summary>
    public int? GatewayMetric { get; init; }

    public Ipv4Mode DnsMode { get; init; } = Ipv4Mode.Automatic;

    /// <summary>Manual IPv4 DNS servers, in order (may be empty: no DNS).</summary>
    public IReadOnlyList<IPAddress> DnsServers { get; init; } = [];

    public static Ipv4Target Automatic { get; } = new();

    /// <summary>
    /// "Use current DHCP configuration": a static draft holding the address, prefix, gateway and DNS servers currently
    /// in use. Self-assigned (169.254) or missing values are never copied; <paramref name="notes"/> says what was left out.
    /// Nothing is changed on the network.
    /// </summary>
    /// <param name="current">Current configuration.</param>
    /// <param name="notes">Explanations for the user.</param>
    public static Ipv4Target StaticDraftFrom(Ipv4Snapshot current, out IReadOnlyList<string> notes)
    {
        ArgumentNullException.ThrowIfNull(current);
        var list = new List<string>();
        var primary = current.PrimaryAddress;
        if (primary is null)
        {
            list.Add(current.Addresses.Any(a => a.IsAutomaticPrivate)
                ? "The interface only has a self-assigned address (169.254.x.x): it was not copied. Enter the address manually."
                : "The interface has no IPv4 address: enter the address manually.");
        }

        var gateway = current.Gateway is { } g && !g.Equals(IPAddress.Any) ? g : null;
        if (gateway is null)
        {
            list.Add("No IPv4 gateway in use: the draft has none (add one if this network needs it).");
        }

        var dns = current.DnsServers.Where(d => !d.Equals(IPAddress.Any)).Distinct().ToArray();
        if (dns.Length == 0)
        {
            list.Add("No IPv4 DNS server in use: the draft has none.");
        }

        if (current.AddressMode == Ipv4Mode.Automatic && primary is not null)
        {
            list.Add($"{primary.Address} is the address currently leased by DHCP. Keeping it as a static address can conflict when the DHCP server gives it to another device: reserve it on the DHCP server or change the last part to an address outside the DHCP pool.");
        }

        notes = list;
        return new Ipv4Target
        {
            AddressMode = Ipv4Mode.Static,
            Address = primary?.Address,
            PrefixLength = primary?.PrefixLength ?? 0,
            Gateway = gateway,
            GatewayMetric = null,
            DnsMode = Ipv4Mode.Static,
            DnsServers = dns,
        };
    }

    /// <summary>
    /// The target that would put <paramref name="snapshot"/> back (rollback, "Restore previous configuration"),
    /// or null when it cannot be represented faithfully (see <see cref="Ipv4Snapshot.Blockers"/>).
    /// </summary>
    /// <param name="snapshot">Configuration captured before a change.</param>
    public static Ipv4Target? FromSnapshot(Ipv4Snapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Blockers().Count > 0)
        {
            return null;
        }

        var dnsMode = snapshot.DnsMode;
        var dns = snapshot.StaticDnsServers;
        if (snapshot.AddressMode == Ipv4Mode.Static)
        {
            // A static address never has automatic DNS on Windows: what is in use is the manual list.
            dnsMode = Ipv4Mode.Static;
            if (dns.Count == 0 && snapshot.DnsMode != Ipv4Mode.Automatic)
            {
                dns = snapshot.DnsServers;
            }
        }
        else if (dnsMode == Ipv4Mode.Unknown)
        {
            return null;
        }

        if (snapshot.AddressMode == Ipv4Mode.Automatic)
        {
            return new Ipv4Target { AddressMode = Ipv4Mode.Automatic, DnsMode = dnsMode, DnsServers = dnsMode == Ipv4Mode.Static ? dns : [] };
        }

        return snapshot.PrimaryAddress is not { } primary
            ? null
            : new Ipv4Target
            {
                AddressMode = Ipv4Mode.Static,
                Address = primary.Address,
                PrefixLength = primary.PrefixLength,
                Gateway = snapshot.Gateway,
                GatewayMetric = snapshot.GatewayMetric,
                DnsMode = Ipv4Mode.Static,
                DnsServers = dns,
            };
    }

    /// <summary>True when the address part (mode, address, prefix, gateway, metric) is already as in <paramref name="current"/>.</summary>
    /// <param name="current">Current configuration.</param>
    public bool AddressPartMatches(Ipv4Snapshot current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (AddressMode != current.AddressMode)
        {
            return false;
        }

        if (AddressMode == Ipv4Mode.Automatic)
        {
            return true;
        }

        var usable = current.Addresses.Where(a => !a.IsAutomaticPrivate).ToList();
        return usable.Count == 1 && Equals(usable[0].Address, Address) && usable[0].PrefixLength == PrefixLength
               && Equals(current.Gateway, Gateway) && current.Gateways.Count <= 1
               && (GatewayMetric is null || current.GatewayMetric == GatewayMetric);
    }

    /// <summary>True when the DNS part is already as in <paramref name="current"/>.</summary>
    /// <param name="current">Current configuration.</param>
    public bool DnsPartMatches(Ipv4Snapshot current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return DnsMode == Ipv4Mode.Automatic
            ? current.DnsMode == Ipv4Mode.Automatic
            : current.DnsMode == Ipv4Mode.Static && current.StaticDnsServers.SequenceEqual(DnsServers)
              || (current.AddressMode == Ipv4Mode.Static && DnsServers.Count == 0 && current.StaticDnsServers.Count == 0 && current.DnsServers.Count == 0);
    }

    /// <summary>Read-back check: the interface is configured as requested.</summary>
    /// <param name="current">Configuration read after the change.</param>
    public bool Matches(Ipv4Snapshot current) => AddressPartMatches(current) && DnsPartMatches(current);

    /// <summary>"Static 192.168.1.50/24, gateway 192.168.1.1, DNS 1.1.1.1, 8.8.8.8".</summary>
    public string Describe()
    {
        var address = AddressMode == Ipv4Mode.Automatic
            ? "Automatic address (DHCP)"
            : string.Create(CultureInfo.InvariantCulture,
                $"Static {Address?.ToString() ?? "(no address)"}/{PrefixLength}, gateway {Gateway?.ToString() ?? "none"}{(GatewayMetric is { } m ? $" (metric {m})" : string.Empty)}");
        var dns = DnsMode == Ipv4Mode.Automatic
            ? "automatic DNS"
            : DnsServers.Count == 0 ? "no DNS server" : "DNS " + string.Join(", ", DnsServers);
        return $"{address}; {dns}";
    }

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["addressMode"] = Ipv4Snapshot.ModeName(AddressMode),
            ["dnsMode"] = Ipv4Snapshot.ModeName(DnsMode),
            ["dnsServers"] = new JsonArray(DnsServers.Select(d => (JsonNode?)JsonValue.Create(d.ToString())).ToArray()),
        };
        if (AddressMode == Ipv4Mode.Static)
        {
            o["address"] = Address?.ToString();
            o["prefixLength"] = PrefixLength;
            o["gateway"] = Gateway?.ToString();
            if (GatewayMetric is { } metric)
            {
                o["gatewayMetric"] = metric;
            }
        }

        return o;
    }

    /// <summary>Reads a target strictly; null when anything is malformed (a request is never guessed).</summary>
    /// <param name="node">JSON node.</param>
    public static Ipv4Target? FromJson(JsonNode? node)
    {
        if (node is not JsonObject o)
        {
            return null;
        }

        var addressMode = Ipv4Snapshot.ParseMode(JsonRead.Text(o, "addressMode"));
        var dnsMode = Ipv4Snapshot.ParseMode(JsonRead.Text(o, "dnsMode"));
        if (addressMode == Ipv4Mode.Unknown || dnsMode == Ipv4Mode.Unknown)
        {
            return null;
        }

        var dns = new List<IPAddress>();
        try
        {
            foreach (var text in JsonRead.Strings(o, "dnsServers"))
            {
                if (!Ipv4Math.TryParseAddress(text, out var d))
                {
                    return null;
                }

                dns.Add(d);
            }
        }
        catch (FormatException)
        {
            return null;
        }

        var target = new Ipv4Target { AddressMode = addressMode, DnsMode = dnsMode, DnsServers = dns };
        if (addressMode == Ipv4Mode.Automatic)
        {
            return target;
        }

        if (!Ipv4Math.TryParseAddress(JsonRead.Text(o, "address"), out var address) || JsonRead.Int(o, "prefixLength") is not { } prefix)
        {
            return null;
        }

        IPAddress? gateway = null;
        if (o["gateway"] is not null)
        {
            if (!Ipv4Math.TryParseAddress(JsonRead.Text(o, "gateway"), out var g))
            {
                return null;
            }

            gateway = g;
        }

        return target with { Address = address, PrefixLength = prefix, Gateway = gateway, GatewayMetric = JsonRead.Int(o, "gatewayMetric") };
    }
}
