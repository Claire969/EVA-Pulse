using System.Globalization;

namespace EvaPulse.Core.AccessPoints;

/// <summary>A 48-bit MAC address (an access point BSSID). Comparisons ignore formatting and case.</summary>
public readonly record struct MacAddress
{
    private MacAddress(ulong value) => Value = value;

    /// <summary>The 48 bits, most significant byte first.</summary>
    public ulong Value { get; }

    /// <summary>
    /// Locally administered bit set: the address was not assigned by a manufacturer
    /// (randomized, virtual or derived BSSID), so no manufacturer can be inferred from it.
    /// </summary>
    public bool IsLocallyAdministered => ((Value >> 40) & 0x02) != 0;

    /// <summary>Group (multicast) bit set: never a valid access point address.</summary>
    public bool IsMulticast => ((Value >> 40) & 0x01) != 0;

    /// <summary>The first <paramref name="bits"/> bits (24, 28 or 36 for IEEE MA-L, MA-M, MA-S).</summary>
    public ulong Prefix(int bits) => bits is > 0 and <= 48
        ? Value >> (48 - bits)
        : throw new ArgumentOutOfRangeException(nameof(bits));

    /// <summary>Accepts "aa:bb:cc:dd:ee:ff", "AA-BB-CC-DD-EE-FF", "aabb.ccdd.eeff" or 12 hexadecimal digits.</summary>
    public static bool TryParse(string? text, out MacAddress address)
    {
        address = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        ulong value = 0;
        var digits = 0;
        foreach (var c in text.Trim())
        {
            if (c is ':' or '-' or '.')
            {
                continue;
            }

            var nibble = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'f' => c - 'a' + 10,
                >= 'A' and <= 'F' => c - 'A' + 10,
                _ => -1,
            };
            if (nibble < 0 || ++digits > 12)
            {
                return false;
            }

            value = (value << 4) | (uint)nibble;
        }

        if (digits != 12)
        {
            return false;
        }

        address = new MacAddress(value);
        return true;
    }

    /// <summary>Canonical key: lower case, colon separated ("aa:bb:cc:dd:ee:ff").</summary>
    public override string ToString() => Format(':', upper: false);

    /// <summary>Display form: upper case, colon separated ("AA:BB:CC:DD:EE:FF").</summary>
    public string ToDisplayString() => Format(':', upper: true);

    private string Format(char separator, bool upper)
    {
        var parts = new string[6];
        for (var i = 0; i < 6; i++)
        {
            var b = (byte)(Value >> (40 - (8 * i)));
            parts[i] = b.ToString(upper ? "X2" : "x2", CultureInfo.InvariantCulture);
        }

        return string.Join(separator, parts);
    }
}
