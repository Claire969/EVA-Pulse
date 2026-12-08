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

    /// <summary>r5.4: hue (0 … 360), saturation and lightness (0 … 100) — the editor's picker.</summary>
    public (double Hue, double Saturation, double Lightness) ToHsl()
    {
        double r = R / 255.0, g = G / 255.0, b = B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        var l = (max + min) / 2;
        if (max - min < 1e-9)
        {
            return (0, 0, l * 100);
        }

        var d = max - min;
        var sat = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        double h = max == r ? ((g - b) / d) + (g < b ? 6 : 0) : max == g ? ((b - r) / d) + 2 : ((r - g) / d) + 4;
        return (h * 60, sat * 100, l * 100);
    }

    /// <summary>r5.4: an opaque colour from hue (0 … 360), saturation and lightness (0 … 100).</summary>
    public static ThemeColor FromHsl(double hue, double saturation, double lightness)
    {
        var h = ((hue % 360) + 360) % 360 / 360;
        var s = Math.Clamp(saturation, 0, 100) / 100;
        var l = Math.Clamp(lightness, 0, 100) / 100;
        if (s < 1e-9)
        {
            var v = (byte)Math.Round(l * 255);
            return new ThemeColor(v, v, v);
        }

        var q = l < 0.5 ? l * (1 + s) : l + s - (l * s);
        var p = (2 * l) - q;
        static double Channel(double p, double q, double t)
        {
            t = t < 0 ? t + 1 : t > 1 ? t - 1 : t;
            return t < 1 / 6.0 ? p + ((q - p) * 6 * t) : t < 0.5 ? q : t < 2 / 3.0 ? p + ((q - p) * ((2 / 3.0) - t) * 6) : p;
        }

        byte B8(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
        return new ThemeColor(B8(Channel(p, q, h + (1 / 3.0))), B8(Channel(p, q, h)), B8(Channel(p, q, h - (1 / 3.0))));
    }
}
