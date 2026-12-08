using System.Globalization;
using EvaPulse.Core.Ipv4;

namespace EvaPulse.Presentation.IpConfig;

/// <summary>The five editable fields of an IP Configuration instance.</summary>
public enum DraftField
{
    Address,
    Mask,
    Gateway,
    Dns1,
    Dns2,
}

/// <summary>The five draft values as text (what the rows show). Blank gateway / DNS = none.</summary>
/// <param name="Address">IPv4 address.</param>
/// <param name="Mask">Dotted mask.</param>
/// <param name="Gateway">Default gateway or "".</param>
/// <param name="Dns1">First DNS server or "".</param>
/// <param name="Dns2">Second DNS server or "".</param>
public sealed record DraftValues(string Address, string Mask, string Gateway, string Dns1, string Dns2)
{
    public static readonly DraftValues Blank = new(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);

    /// <summary>From an address, prefix, gateway and DNS list (DNS beyond the second are not rows; see DraftTarget).</summary>
    /// <param name="address">Address.</param>
    /// <param name="prefixLength">Prefix length.</param>
    /// <param name="gateway">Gateway or null.</param>
    /// <param name="dns">DNS servers in order.</param>
    public static DraftValues From(System.Net.IPAddress address, int prefixLength, System.Net.IPAddress? gateway, IReadOnlyList<System.Net.IPAddress> dns)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(dns);
        return new DraftValues(
            address.ToString(),
            Ipv4Math.Mask(prefixLength).ToString(),
            gateway?.ToString() ?? string.Empty,
            dns.Count > 0 ? dns[0].ToString() : string.Empty,
            dns.Count > 1 ? dns[1].ToString() : string.Empty);
    }

    /// <summary>From a DHCP lease (current or remembered).</summary>
    /// <param name="lease">Lease.</param>
    public static DraftValues FromLease(DhcpLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        return From(lease.Address, lease.PrefixLength, lease.Gateway, lease.DnsServers);
    }

    /// <summary>One row's value; null when that value does not exist (no gateway, no second DNS).</summary>
    /// <param name="field">Row.</param>
    public string? Get(DraftField field)
    {
        var value = field switch
        {
            DraftField.Address => Address,
            DraftField.Mask => Mask,
            DraftField.Gateway => Gateway,
            DraftField.Dns1 => Dns1,
            _ => Dns2,
        };
        return value.Length == 0 ? null : value;
    }
}

/// <summary>
/// Edit model of the four-octet IPv4 control. Pure (unit-tested); the WPF control only moves the caret.
/// Values are never clamped, truncated or "corrected": what the user typed or pasted is kept and reported invalid.
/// </summary>
public static class Ipv4Octets
{
    /// <summary>Message for an empty IPv4 or mask row (shown only after the user edited the draft and left that row).</summary>
    public const string Required = "Required.";

    /// <summary>"192.168..5" → ["192", "168", "", "5"]; "" → four empty octets. More than three dots: the rest stays in the last octet.</summary>
    /// <param name="text">Field text.</param>
    public static string[] Split(string? text)
    {
        var parts = (text ?? string.Empty).Split('.', 4);
        var octets = new string[4];
        for (var i = 0; i < 4; i++)
        {
            octets[i] = i < parts.Length ? parts[i] : string.Empty;
        }

        return octets;
    }

    /// <summary>Four octets → field text; all empty → "" (an intentionally blank optional field).</summary>
    /// <param name="octets">Four octets.</param>
    public static string Join(IReadOnlyList<string> octets)
    {
        ArgumentNullException.ThrowIfNull(octets);
        return octets.All(string.IsNullOrEmpty) ? string.Empty : string.Join('.', octets);
    }

    /// <summary>1–3 digits, 0–255. An empty octet is incomplete, not invalid.</summary>
    /// <param name="octet">Octet text.</param>
    public static bool IsValidOctet(string? octet) =>
        octet is { Length: >= 1 and <= 3 } && octet.All(char.IsAsciiDigit)
        && int.Parse(octet, NumberStyles.None, CultureInfo.InvariantCulture) <= 255;

    /// <summary>Octet to mark red: not empty and not a valid octet (letters, 256, more than three digits).</summary>
    /// <param name="octet">Octet text.</param>
    public static bool IsInvalidOctet(string? octet) => !string.IsNullOrEmpty(octet) && !IsValidOctet(octet);

    /// <summary>All four octets typed (valid or not): the field can be judged without waiting for the user to leave it.</summary>
    /// <param name="text">Field text.</param>
    public static bool IsComplete(string? text) => Split(text).All(o => o.Length > 0);

    /// <summary>All octets empty.</summary>
    /// <param name="text">Field text.</param>
    public static bool IsBlank(string? text) => string.IsNullOrWhiteSpace(text) || Split(text).All(o => o.Length == 0);

    /// <summary>
    /// Pasted text for a field. A mask field (<paramref name="allowPrefix"/>) turns "/24" (or "/ 24") into "255.255.255.0";
    /// everything else is kept as typed (trimmed) so invalid input stays visible and is reported — never silently fixed.
    /// </summary>
    /// <param name="pasted">Clipboard text.</param>
    /// <param name="allowPrefix">Mask field.</param>
    public static string NormalizePaste(string? pasted, bool allowPrefix)
    {
        var text = (pasted ?? string.Empty).Trim();
        if (allowPrefix && text.StartsWith('/') && Ipv4Math.TryParsePrefix(text, out var prefix))
        {
            return Ipv4Math.Mask(prefix).ToString();
        }

        return text;
    }

    /// <summary>Error text for one field, or null. Required fields: address and mask; gateway and DNS may stay blank.</summary>
    /// <param name="field">Field.</param>
    /// <param name="text">Field text.</param>
    public static string? FieldProblem(DraftField field, string? text)
    {
        var blank = IsBlank(text);
        if (blank)
        {
            return field is DraftField.Address or DraftField.Mask ? Required : null;
        }

        var octets = Split(text);
        if (octets.Any(IsInvalidOctet))
        {
            return "Each part must be a number from 0 to 255.";
        }

        if (!IsComplete(text))
        {
            return "Incomplete address (four parts).";
        }

        if (field == DraftField.Mask)
        {
            return Ipv4Math.TryParsePrefix(text, out var prefix) && prefix >= 1
                ? null
                : "Not a valid mask: the ones must be contiguous (e.g. 255.255.255.0).";
        }

        return Ipv4Math.TryParseAddress(text, out _) ? null : "Not a valid IPv4 address (no leading zeros, e.g. 010).";
    }
}
