using System.Globalization;

namespace EvaPulse.Presentation.Themes;

/// <summary>r5.3 — an sRGB colour of a theme (#RRGGBB or #AARRGGBB), with the WCAG contrast arithmetic used to validate themes.</summary>
public readonly record struct ThemeColor(byte R, byte G, byte B, byte A = 255)
{
    /// <summary>Parses "#RRGGBB" or "#AARRGGBB" (hex digits only; nothing else is accepted).</summary>
    public static bool TryParse(string? text, out ThemeColor color)
    {
        color = default;
        if (text is null || text.Length is not (7 or 9) || text[0] != '#')
        {
            return false;
        }

        for (var i = 1; i < text.Length; i++)
        {
            if (!Uri.IsHexDigit(text[i]))
            {
                return false;
            }
        }

        string hex = text;
        byte Hex(int at) => byte.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        color = hex.Length == 7 ? new ThemeColor(Hex(1), Hex(3), Hex(5)) : new ThemeColor(Hex(3), Hex(5), Hex(7), Hex(1));
        return true;
    }

    public static ThemeColor Parse(string text) => TryParse(text, out var c) ? c : throw new FormatException($"Not a colour: {text}");

    public override string ToString() => A == 255
        ? string.Create(CultureInfo.InvariantCulture, $"#{R:X2}{G:X2}{B:X2}")
        : string.Create(CultureInfo.InvariantCulture, $"#{A:X2}{R:X2}{G:X2}{B:X2}");

    /// <summary>This colour drawn with <paramref name="opacity"/> over an opaque <paramref name="under"/> (what the eye sees).</summary>
    public ThemeColor Over(ThemeColor under, double opacity = 1)
    {
        var a = Math.Clamp(opacity * A / 255.0, 0, 1);
        byte Mix(byte top, byte bottom) => (byte)Math.Round((top * a) + (bottom * (1 - a)));
        return new ThemeColor(Mix(R, under.R), Mix(G, under.G), Mix(B, under.B));
    }

    /// <summary>Linear mix toward <paramref name="other"/> (0 = this, 1 = other), opaque.</summary>
    public ThemeColor Mix(ThemeColor other, double amount) => other.Over(this, amount);

    /// <summary>Same colour with another alpha.</summary>
    public ThemeColor WithAlpha(double alpha) => this with { A = (byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255) };

    /// <summary>WCAG relative luminance (alpha ignored).</summary>
    public double Luminance
    {
        get
        {
            static double Channel(byte v)
            {
                var c = v / 255.0;
                return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }

            return (0.2126 * Channel(R)) + (0.7152 * Channel(G)) + (0.0722 * Channel(B));
        }
    }

    /// <summary>WCAG contrast ratio (1 … 21) between two opaque colours.</summary>
    public static double Contrast(ThemeColor a, ThemeColor b)
    {
        var (hi, lo) = a.Luminance >= b.Luminance ? (a.Luminance, b.Luminance) : (b.Luminance, a.Luminance);
        return (hi + 0.05) / (lo + 0.05);
    }

    public bool IsDark => Luminance < 0.18;
}
