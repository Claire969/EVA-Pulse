using System.Globalization;
using System.Net;

namespace EvaPulse.Core.Ipv4;

/// <summary>Risks the user must explicitly accept before a change is written.</summary>
public enum Ipv4Acknowledgement
{
    /// <summary>The static address is the one currently leased by DHCP.</summary>
    LeaseAddressAsStatic,

    /// <summary>The default gateway (default route) changes, is added or is removed.</summary>
    DefaultRouteChange,

    /// <summary>A static configuration is replaced by DHCP.</summary>
    ReturnToDhcp,
}

/// <summary>Validation outcome: errors block the change; warnings inform; acknowledgements must be ticked.</summary>
/// <param name="Errors">Blocking problems.</param>
/// <param name="Warnings">Information the user should read.</param>
/// <param name="Required">Risks to accept explicitly.</param>
public sealed record Ipv4ValidationResult(IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings, IReadOnlySet<Ipv4Acknowledgement> Required)
{
    public bool IsValid => Errors.Count == 0;
}

/// <summary>
/// Validates a requested IPv4 configuration against the interface's current one. Pure; used by the editor and
/// again by the elevated helper right before writing. It never claims that an address is free: conflicts can only
/// be checked best-effort (see the on-link check) and the DHCP pool is not known to EVA Pulse.
/// </summary>
public static class Ipv4Validator
{
    public const int MaximumDnsServers = 8;

    /// <summary>Validates <paramref name="target"/>; <paramref name="current"/> null means the interface was not found.</summary>
    /// <param name="target">Requested configuration.</param>
    /// <param name="current">Configuration read now.</param>
    public static Ipv4ValidationResult Validate(Ipv4Target target, Ipv4Snapshot? current)
    {
        ArgumentNullException.ThrowIfNull(target);
        var errors = new List<string>();
        var warnings = new List<string>();
        var required = new HashSet<Ipv4Acknowledgement>();

        if (current is null)
        {
            errors.Add("The interface was not found (removed or renamed by Windows). Nothing is changed.");
            return new Ipv4ValidationResult(errors, warnings, required);
        }

        errors.AddRange(current.Blockers());
        if (target.AddressMode == Ipv4Mode.Unknown || target.DnsMode == Ipv4Mode.Unknown)
        {
            errors.Add("Choose automatic or manual for the address and for DNS.");
        }

        if (target.AddressMode == Ipv4Mode.Static)
        {
            ValidateStatic(target, current, errors, warnings, required);
        }
        else if (target.AddressMode == Ipv4Mode.Automatic && current.AddressMode == Ipv4Mode.Static)
        {
            required.Add(Ipv4Acknowledgement.ReturnToDhcp);
            warnings.Add("Return to DHCP: the address, mask and gateway will come from the DHCP server. Renewal is not instantaneous; if no server answers, Windows self-assigns 169.254.x.x. The actual result is read back after the change.");
        }

        ValidateDns(target, errors, warnings);

        if (errors.Count == 0 && target.Matches(current))
        {
            errors.Add("The interface already has this configuration: nothing to change.");
        }

        return new Ipv4ValidationResult(errors, warnings, required);
    }

    /// <summary>Address usable as a host address (not 0.x, loopback, multicast, reserved or limited broadcast).</summary>
    /// <param name="address">Address.</param>
    /// <param name="what">"Address", "Gateway"… for the message.</param>
    public static string? HostAddressProblem(IPAddress address, string what)
    {
        ArgumentNullException.ThrowIfNull(address);
        var first = address.GetAddressBytes()[0];
        return first switch
        {
            0 => $"{what} {address} is in 0.0.0.0/8 (\"this network\") and cannot be used.",
            127 => $"{what} {address} is a loopback address.",
            >= 224 and <= 239 => $"{what} {address} is a multicast address.",
            >= 240 => $"{what} {address} is reserved (240.0.0.0/4 or broadcast).",
            _ => null,
        };
    }

    private static void ValidateStatic(Ipv4Target target, Ipv4Snapshot current, List<string> errors, List<string> warnings, HashSet<Ipv4Acknowledgement> required)
    {
        var c = CultureInfo.InvariantCulture;
        if (target.Address is not { } address)
        {
            errors.Add("Enter the IPv4 address.");
            return;
        }

        if (HostAddressProblem(address, "Address") is { } addressProblem)
        {
            errors.Add(addressProblem);
        }
        else if (Ipv4Math.IsAutomaticPrivate(address))
        {
            warnings.Add($"{address} is in the self-assigned range 169.254.0.0/16: only for isolated link-local use.");
        }

        var prefix = target.PrefixLength;
        if (prefix is < 1 or > 32)
        {
            errors.Add("Enter a subnet mask or prefix between /1 and /32.");
            return;
        }

        var mask = Ipv4Math.Mask(prefix);
        var network = Ipv4Math.Network(address, prefix);
        var broadcast = Ipv4Math.Broadcast(address, prefix);
        if (prefix <= 30)
        {
            if (address.Equals(network))
            {
                errors.Add(string.Create(c, $"{address} is the network address of {network}/{prefix} (mask {mask}); choose a host address."));
            }
            else if (address.Equals(broadcast))
            {
                errors.Add(string.Create(c, $"{address} is the broadcast address of {network}/{prefix} (mask {mask}); choose a host address."));
            }
        }
        else if (prefix == 31)
        {
            warnings.Add(string.Create(c, $"/31 (255.255.255.254): point-to-point link (RFC 3021) — both {network} and {broadcast} are usable host addresses, there is no broadcast address."));
        }
        else
        {
            warnings.Add("/32 (255.255.255.255): a single host with no on-link neighbour; nothing else is reachable without a specific route.");
        }

        if (target.Gateway is { } gateway)
        {
            if (HostAddressProblem(gateway, "Gateway") is { } gatewayProblem)
            {
                errors.Add(gatewayProblem);
            }
            else if (gateway.Equals(address))
            {
                errors.Add("The gateway cannot be this computer's own address.");
            }
            else if (prefix == 32)
            {
                errors.Add("With /32 no gateway is on-link. Use a shorter prefix, or no gateway.");
            }
            else if (!Ipv4Math.SameSubnet(address, gateway, prefix))
            {
                errors.Add(string.Create(c, $"Gateway {gateway} is outside the subnet {network}/{prefix} (mask {mask})."));
            }
            else if (prefix <= 30 && (gateway.Equals(network) || gateway.Equals(broadcast)))
            {
                errors.Add(string.Create(c, $"Gateway {gateway} is the network or broadcast address of {network}/{prefix}."));
            }
        }
        else
        {
            warnings.Add("No gateway: only the local subnet will be reachable (normal for isolated equipment).");
        }

        if (target.GatewayMetric is { } metric && (metric < 1 || metric > 9999))
        {
            errors.Add("The gateway metric must be between 1 and 9999 (or automatic).");
        }

        if (target.DnsMode != Ipv4Mode.Static)
        {
            errors.Add("With a static address Windows cannot obtain DNS servers automatically: enter DNS servers manually (the list may be empty).");
        }

        if (target.DnsServers.Any(d => d.Equals(address)))
        {
            warnings.Add("A DNS server is this computer's own address: only correct if a DNS service runs on it.");
        }

        // Risks compared with what is configured now.
        if (current.AddressMode == Ipv4Mode.Automatic && current.PrimaryAddress is { } leased)
        {
            if (leased.Address.Equals(address))
            {
                required.Add(Ipv4Acknowledgement.LeaseAddressAsStatic);
                warnings.Add($"{address} is the address currently leased by DHCP. As a static address it can conflict when the DHCP server leases it to another device. Reserve it on the DHCP server, or use an address outside the DHCP pool.");
            }
            else if (Ipv4Math.SameSubnet(leased.Address, address, Math.Min(prefix, leased.PrefixLength)))
            {
                warnings.Add("EVA Pulse does not know the DHCP pool range: make sure this address is outside the pool or reserved, otherwise the DHCP server may lease it to another device.");
            }
        }

        if (!Equals(current.Gateway, target.Gateway))
        {
            required.Add(Ipv4Acknowledgement.DefaultRouteChange);
            warnings.Add($"The default route changes: gateway {current.Gateway?.ToString() ?? "none"} → {target.Gateway?.ToString() ?? "none"}. Traffic to other networks (and possibly this remote session) may be interrupted.");
        }

        warnings.Add("No address check can guarantee there is no conflict: devices that are off or filtered do not answer.");
    }

    private static void ValidateDns(Ipv4Target target, List<string> errors, List<string> warnings)
    {
        if (target.DnsMode != Ipv4Mode.Static)
        {
            if (target.DnsServers.Count > 0)
            {
                errors.Add("Automatic DNS cannot have a manual server list.");
            }

            return;
        }

        if (target.DnsServers.Count == 0)
        {
            warnings.Add("No DNS server: names will not resolve on this interface (normal for isolated equipment).");
            return;
        }

        if (target.DnsServers.Count > MaximumDnsServers)
        {
            errors.Add(string.Create(CultureInfo.InvariantCulture, $"At most {MaximumDnsServers} DNS servers."));
        }

        foreach (var dns in target.DnsServers)
        {
            var first = dns.GetAddressBytes()[0];
            if (first == 0 || first >= 224)
            {
                errors.Add($"DNS server {dns} is not a usable unicast address.");
            }
        }

        var duplicates = target.DnsServers.GroupBy(d => d).Where(g => g.Count() > 1).Select(g => g.Key.ToString()).ToList();
        if (duplicates.Count > 0)
        {
            errors.Add($"Duplicate DNS server: {string.Join(", ", duplicates)}.");
        }
    }
}

/// <summary>One line of the before / after comparison.</summary>
/// <param name="Field">"Gateway".</param>
/// <param name="Before">Current value.</param>
/// <param name="After">Requested value.</param>
public sealed record Ipv4DiffRow(string Field, string Before, string After)
{
    public bool Changed => !string.Equals(Before, After, StringComparison.Ordinal);
}

/// <summary>Before / after comparison shown before anything is written. Pure.</summary>
public static class Ipv4Diff
{
    public const string None = "—";

    /// <summary>Rows for every field a change can touch, plus IPv6 (always unchanged).</summary>
    /// <param name="current">Current configuration.</param>
    /// <param name="target">Requested configuration.</param>
    public static IReadOnlyList<Ipv4DiffRow> Compute(Ipv4Snapshot current, Ipv4Target target)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(target);
        var c = CultureInfo.InvariantCulture;
        var primary = current.PrimaryAddress;
        var staticTarget = target.AddressMode == Ipv4Mode.Static;
        var ipv6 = current.IPv6Addresses.Count == 0 ? None : string.Join(", ", current.IPv6Addresses);

        return
        [
            new("Address mode", ModeText(current.AddressMode), staticTarget ? "Static" : "Automatic (DHCP)"),
            new("IPv4 address", current.Addresses.Count == 0 ? None : string.Join(", ", current.Addresses.Select(a => a.Address)),
                staticTarget ? target.Address?.ToString() ?? None : "From DHCP"),
            new("Subnet mask", primary is null ? None : string.Create(c, $"{Ipv4Math.Mask(primary.PrefixLength)} (/{primary.PrefixLength})"),
                staticTarget && target.PrefixLength is >= 0 and <= 32 ? string.Create(c, $"{Ipv4Math.Mask(target.PrefixLength)} (/{target.PrefixLength})") : staticTarget ? None : "From DHCP"),
            new("Gateway", current.Gateways.Count == 0 ? None : string.Join(", ", current.Gateways),
                staticTarget ? target.Gateway?.ToString() ?? "None" : "From DHCP"),
            new("Gateway metric", current.GatewayMetric?.ToString(c) ?? "Automatic",
                staticTarget ? target.GatewayMetric?.ToString(c) ?? "Automatic" : "Automatic"),
            new("DNS mode", ModeText(current.DnsMode), target.DnsMode == Ipv4Mode.Static ? "Static" : "Automatic (DHCP)"),
            new("DNS servers", current.DnsServers.Count == 0 ? None : string.Join(", ", current.DnsServers),
                target.DnsMode == Ipv4Mode.Static ? (target.DnsServers.Count == 0 ? "None" : string.Join(", ", target.DnsServers)) : "From DHCP"),
            new("IPv6", ipv6, ipv6),
        ];
    }

    public static string ModeText(Ipv4Mode mode) => mode switch
    {
        Ipv4Mode.Automatic => "Automatic (DHCP)",
        Ipv4Mode.Static => "Static",
        _ => "Unknown",
    };
}
