using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace EvaPulse.Core.Ipv4;

/// <summary>
/// Strict IPv4 text parsing and subnet arithmetic. Pure.
/// <list type="bullet">
/// <item>Addresses must be four decimal octets 0–255 ("192.168.1.10"); short forms ("10.1"), hexadecimal,
/// leading zeros ("010", ambiguous octal) and spaces inside are refused — unlike <see cref="IPAddress.TryParse(string, out IPAddress)"/>.</item>
/// <item>A prefix is accepted as "24", "/24" or a contiguous mask "255.255.255.0".</item>
/// </list>
/// </summary>
public static class Ipv4Math
{
    /// <summary>Parses a dotted-quad IPv4 address strictly.</summary>
    /// <param name="text">Text typed by the user (surrounding spaces are ignored).</param>
    /// <param name="address">Parsed address.</param>
    public static bool TryParseAddress(string? text, out IPAddress address)
    {
        address = IPAddress.None;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var parts = text.Trim().Split('.');
        if (parts.Length != 4)
        {
            return false;
        }

        var bytes = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            var part = parts[i];
            if (part.Length is 0 or > 3 || !part.All(char.IsAsciiDigit) || (part.Length > 1 && part[0] == '0'))
            {
                return false;
            }

            var value = int.Parse(part, NumberStyles.None, CultureInfo.InvariantCulture);
            if (value > 255)
            {
                return false;
            }

            bytes[i] = (byte)value;
        }

        address = new IPAddress(bytes);
        return true;
    }

    /// <summary>Parses "24", "/24" or "255.255.255.0" (contiguous) into a prefix length 0–32.</summary>
    /// <param name="text">Text typed by the user.</param>
    /// <param name="prefixLength">Prefix length.</param>
    public static bool TryParsePrefix(string? text, out int prefixLength)
    {
        prefixLength = -1;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim();
        if (value.StartsWith('/'))
        {
            value = value[1..].Trim();
        }

        if (value.Length is >= 1 and <= 2 && value.All(char.IsAsciiDigit))
        {
            var n = int.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
            if (n is >= 0 and <= 32)
            {
                prefixLength = n;
                return true;
            }

            return false;
        }

        return TryParseAddress(value, out var mask) && TryPrefixOfMask(mask, out prefixLength);
    }

    /// <summary>True when <paramref name="mask"/> is contiguous (ones then zeros); gives its prefix length.</summary>
    /// <param name="mask">Subnet mask.</param>
    /// <param name="prefixLength">Prefix length.</param>
    public static bool TryPrefixOfMask(IPAddress mask, out int prefixLength)
    {
        ArgumentNullException.ThrowIfNull(mask);
        prefixLength = -1;
        if (mask.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var value = ToUInt32(mask);
        var inverted = ~value;
        // Contiguous: the inverted mask is 2^n - 1, i.e. inverted & (inverted + 1) == 0.
        if ((inverted & (inverted + 1)) != 0)
        {
            return false;
        }

        prefixLength = 32 - System.Numerics.BitOperations.PopCount(inverted);
        return true;
    }

    public static uint ToUInt32(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var b = address.GetAddressBytes();
        if (b.Length != 4)
        {
            throw new ArgumentException("Not an IPv4 address.", nameof(address));
        }

        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    public static IPAddress FromUInt32(uint value) =>
        new(new byte[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value });

    public static uint MaskValue(int prefixLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(prefixLength, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(prefixLength, 32);
        return prefixLength == 0 ? 0u : uint.MaxValue << (32 - prefixLength);
    }

    /// <summary>"255.255.255.0" for 24.</summary>
    /// <param name="prefixLength">0–32.</param>
    public static IPAddress Mask(int prefixLength) => FromUInt32(MaskValue(prefixLength));

    /// <summary>Network address (all host bits 0).</summary>
    /// <param name="address">Any address in the subnet.</param>
    /// <param name="prefixLength">0–32.</param>
    public static IPAddress Network(IPAddress address, int prefixLength) => FromUInt32(ToUInt32(address) & MaskValue(prefixLength));

    /// <summary>Broadcast address (all host bits 1).</summary>
    /// <param name="address">Any address in the subnet.</param>
    /// <param name="prefixLength">0–32.</param>
    public static IPAddress Broadcast(IPAddress address, int prefixLength) => FromUInt32(ToUInt32(address) | ~MaskValue(prefixLength));

    /// <summary>True when both addresses are in the same subnet of length <paramref name="prefixLength"/>.</summary>
    /// <param name="a">First address.</param>
    /// <param name="b">Second address.</param>
    /// <param name="prefixLength">0–32.</param>
    public static bool SameSubnet(IPAddress a, IPAddress b, int prefixLength)
    {
        var mask = MaskValue(prefixLength);
        return (ToUInt32(a) & mask) == (ToUInt32(b) & mask);
    }

    /// <summary>169.254.0.0/16 (APIPA, self-assigned when DHCP does not answer).</summary>
    /// <param name="address">Address.</param>
    public static bool IsAutomaticPrivate(IPAddress address) => address.GetAddressBytes() is [169, 254, _, _];

    /// <summary>Index of the first character of the last octet ("192.168.1.|10"), to select it in an edit box.</summary>
    /// <param name="text">Address text.</param>
    public static int LastOctetStart(string? text) => text is null ? 0 : text.LastIndexOf('.') + 1;

    /// <summary>Text form of an address, or an empty string.</summary>
    /// <param name="address">Address.</param>
    public static string Text(IPAddress? address) => address?.ToString() ?? string.Empty;
}
