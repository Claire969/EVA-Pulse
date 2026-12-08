using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EvaPulse.Presentation.Themes;

/// <summary>Outcome of reading a theme file: a theme, or the reasons it was refused (nothing is changed then).</summary>
public sealed record ThemeParseResult(ThemeDefinition? Theme, IReadOnlyList<string> Errors)
{
    public bool IsValid => Theme is not null;
}

/// <summary>
/// r5.3 — the portable theme format (<c>.evatheme</c>, UTF-8 JSON, schema 1). Strict: bounded size and depth, known keys
/// only, typed and finite values within their ranges, opaque #RRGGBB colours, readable contrast. A theme is data only:
/// no XAML, script, path, URL, font or resource reference is read or written. Official themes go through the same
/// reader. See docs/THEME_FORMAT.md.
/// </summary>
public static class ThemeFile
{
    public const int SchemaVersion = 1;

    public const string Extension = ".evatheme";

    /// <summary>Largest accepted file (UTF-8 bytes).</summary>
    public const int MaxBytes = 16 * 1024;

    public const int MaxNameLength = 48;

    /// <summary>Contrast floors (WCAG ratios): body text, secondary text, non-text UI (icons, arcs, status marks).</summary>
    public const double TextContrast = 4.5;

    public const double UiContrast = 3.0;

    /// <summary>Colours every file must give.</summary>
    public static readonly IReadOnlyList<string> RequiredColors =
        ["background", "surface", "border", "accent", "foreground", "secondary", "healthy", "warning"];

    /// <summary>Colours a file may give (otherwise derived from the required ones).</summary>
    public static readonly IReadOnlyList<string> OptionalColors =
        ["error", "inset", "muted", "hover", "selection", "focus", "disabled", "accentFill", "onAccent", "notice", "zone",
         "surfaceAlt", "series1", "series2", "series3", "series4", "band24"];

    /// <summary>Appearance keys with their inclusive ranges and defaults.</summary>
    public static readonly IReadOnlyDictionary<string, (double Min, double Max, double Default)> AppearanceRanges =
        new Dictionary<string, (double, double, double)>(StringComparer.Ordinal)
        {
            ["surfaceOpacity"] = (0.6, 1, 1),
            ["cornerRadius"] = (0, 12, 6),
            ["density"] = (0.85, 1.2, 1),
            ["instrumentStroke"] = (2, 10, 6),
            ["glowIntensity"] = (0, 1, 0.35),
            ["motionIntensity"] = (0, 1, 1),
        };

    private static readonly HashSet<string> RootKeys = new(StringComparer.Ordinal) { "schemaVersion", "name", "author", "colors", "appearance" };

    /// <summary>Reads a theme file. <paramref name="id"/> is assigned by the caller (never taken from the file).</summary>
    public static ThemeParseResult Parse(string? json, string id, bool official = false)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return Fail("The file is empty.");
        }

        if (Encoding.UTF8.GetByteCount(json) > MaxBytes)
        {
            return Fail($"The file is larger than {MaxBytes / 1024} KB: not a theme file.");
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 4, CommentHandling = JsonCommentHandling.Disallow });
            Materialize(node); // objects are built lazily: repeated keys surface here, inside the guard
        }
        catch (JsonException ex)
        {
            return Fail($"Not valid JSON: {Short(ex.Message)}");
        }
        catch (ArgumentException)
        {
            return Fail("Not valid JSON: a key is repeated.");
        }

        if (node is not JsonObject root)
        {
            return Fail("The file must contain one JSON object.");
        }

        foreach (var key in root.Select(p => p.Key).Where(k => !RootKeys.Contains(k)))
        {
            errors.Add($"Unknown key \"{Short(key)}\" (not supported by schema {SchemaVersion}).");
        }

        if (root["schemaVersion"] is not JsonValue version || !version.TryGetValue(out int schema))
        {
            errors.Add("\"schemaVersion\" is missing or not a whole number.");
        }
        else if (schema != SchemaVersion)
        {
            errors.Add(schema > SchemaVersion
                ? $"Schema {schema} is newer than this version of EVA Pulse supports ({SchemaVersion})."
                : $"Schema {schema} is not supported (expected {SchemaVersion}).");
        }

        var name = Text(root, "name", required: true, errors);
        var author = Text(root, "author", required: false, errors);

        var colors = new Dictionary<string, ThemeColor>(StringComparer.Ordinal);
        if (root["colors"] is not JsonObject colorNode)
        {
            errors.Add("\"colors\" is missing or not an object.");
        }
        else
        {
            foreach (var (key, value) in colorNode)
            {
                if (!RequiredColors.Contains(key) && !OptionalColors.Contains(key))
                {
                    errors.Add($"Unknown colour \"{Short(key)}\".");
                }
                else if (value is not JsonValue v || !v.TryGetValue(out string? text) || text.Length != 7 || !ThemeColor.TryParse(text, out var color))
                {
                    errors.Add($"Colour \"{key}\" must be written #RRGGBB.");
                }
                else
                {
                    colors[key] = color;
                }
            }

            errors.AddRange(RequiredColors.Where(k => !colorNode.ContainsKey(k)).Select(k => $"Colour \"{k}\" is required."));
        }

        var appearance = new Dictionary<string, double>(StringComparer.Ordinal);
        if (root["appearance"] is { } appearanceNode)
        {
            if (appearanceNode is not JsonObject a)
            {
                errors.Add("\"appearance\" must be an object.");
            }
            else
            {
                foreach (var (key, value) in a)
                {
                    if (!AppearanceRanges.TryGetValue(key, out var range))
                    {
                        errors.Add($"Unknown appearance setting \"{Short(key)}\" (not supported by schema {SchemaVersion}).");
                    }
                    else if (value is not JsonValue v || !v.TryGetValue(out double number) || !double.IsFinite(number))
                    {
                        errors.Add($"\"{key}\" must be a number.");
                    }
                    else if (number < range.Min || number > range.Max)
                    {
                        errors.Add(string.Create(CultureInfo.InvariantCulture, $"\"{key}\" must be between {range.Min} and {range.Max}."));
                    }
                    else
                    {
                        appearance[key] = number;
                    }
                }
            }
        }

        if (errors.Count > 0)
        {
            return new ThemeParseResult(null, errors);
        }

        return Build(id, name!, author, colors, appearance, official);

        ThemeParseResult Fail(string message) => new(null, [message]);
    }

    /// <summary>
    /// r5.4: builds and validates a theme from its stated values (the file reader and the Space Shipyard editor use this
    /// one path): required colours present, appearance within range, colours derived, contrast checked.
    /// </summary>
    /// <param name="id">Theme id (assigned by the caller).</param>
    /// <param name="name">Name (1 … 48 printable characters).</param>
    /// <param name="author">Optional author.</param>
    /// <param name="colors">Stated colours (required ones and explicit overrides; opaque).</param>
    /// <param name="appearance">Stated appearance values (absent: defaults).</param>
    /// <param name="official">Official theme.</param>
    public static ThemeParseResult Build(string id, string name, string? author, IReadOnlyDictionary<string, ThemeColor> colors,
        IReadOnlyDictionary<string, double> appearance, bool official = false)
    {
        ArgumentNullException.ThrowIfNull(colors);
        ArgumentNullException.ThrowIfNull(appearance);
        var errors = new List<string>();
        errors.AddRange(CheckText("name", name, required: true));
        errors.AddRange(CheckText("author", author, required: false));
        errors.AddRange(RequiredColors.Where(k => !colors.ContainsKey(k)).Select(k => $"Colour \"{k}\" is required."));
        errors.AddRange(colors.Keys.Where(k => !RequiredColors.Contains(k) && !OptionalColors.Contains(k)).Select(k => $"Unknown colour \"{Short(k)}\"."));
        errors.AddRange(colors.Where(c => c.Value.A != 255).Select(c => $"Colour \"{c.Key}\" must be opaque (#RRGGBB)."));
        foreach (var (key, value) in appearance)
        {
            if (!AppearanceRanges.TryGetValue(key, out var range))
            {
                errors.Add($"Unknown appearance setting \"{Short(key)}\" (not supported by schema {SchemaVersion}).");
            }
            else if (!double.IsFinite(value) || value < range.Min || value > range.Max)
            {
                errors.Add(string.Create(CultureInfo.InvariantCulture, $"\"{key}\" must be between {range.Min} and {range.Max}."));
            }
        }

        if (errors.Count > 0)
        {
            return new ThemeParseResult(null, errors);
        }

        double Look(string key) => appearance.TryGetValue(key, out var v) ? v : AppearanceRanges[key].Default;
        var theme = new ThemeDefinition
        {
            Id = id,
            Name = name.Trim(),
            Author = string.IsNullOrWhiteSpace(author) ? null : author.Trim(),
            IsOfficial = official,
            Palette = Derive(colors),
            Appearance = new ThemeAppearance
            {
                SurfaceOpacity = Look("surfaceOpacity"),
                CornerRadius = Look("cornerRadius"),
                Density = Look("density"),
                InstrumentStroke = Look("instrumentStroke"),
                GlowIntensity = Look("glowIntensity"),
                MotionIntensity = Look("motionIntensity"),
            },
            ExplicitColors = new HashSet<string>(colors.Keys, StringComparer.Ordinal),
        };
        errors.AddRange(CheckContrast(theme));
        return errors.Count > 0 ? new ThemeParseResult(null, errors) : new ThemeParseResult(theme, []);
    }

    /// <summary>The colours a theme states (required + explicit overrides), with their values: what a file or the editor keeps.</summary>
    public static IReadOnlyDictionary<string, ThemeColor> StatedColors(ThemeDefinition theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        return Colors(theme.Palette).Where(c => RequiredColors.Contains(c.Key) || theme.ExplicitColors.Contains(c.Key))
            .ToDictionary(c => c.Key, c => c.Color, StringComparer.Ordinal);
    }

    /// <summary>A theme's appearance values by file key.</summary>
    public static IReadOnlyDictionary<string, double> AppearanceValues(ThemeAppearance a)
    {
        ArgumentNullException.ThrowIfNull(a);
        return new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["surfaceOpacity"] = a.SurfaceOpacity,
            ["cornerRadius"] = a.CornerRadius,
            ["density"] = a.Density,
            ["instrumentStroke"] = a.InstrumentStroke,
            ["glowIntensity"] = a.GlowIntensity,
            ["motionIntensity"] = a.MotionIntensity,
        };
    }

    private static IEnumerable<string> CheckText(string key, string? text, bool required)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            if (required)
            {
                yield return $"\"{key}\" is required.";
            }

            yield break;
        }

        var t = text.Trim();
        if (t.Length > MaxNameLength || t.Any(char.IsControl))
        {
            yield return $"\"{key}\" must be 1 to {MaxNameLength} printable characters.";
        }
    }

    /// <summary>
    /// Writes a theme with the colours it states (required + explicit overrides; r5.4): derived colours are left to the
    /// reader, which derives them identically, so the theme reads back with the same palette and the same overrides.
    /// </summary>
    public static string Serialize(ThemeDefinition theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        var colors = new JsonObject();
        var stated = StatedColors(theme);
        foreach (var (key, color) in Colors(theme.Palette).Where(c => stated.ContainsKey(c.Key)))
        {
            colors[key] = color.ToString();
        }

        var a = theme.Appearance;
        var root = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["name"] = theme.Name,
        };
        if (!string.IsNullOrEmpty(theme.Author))
        {
            root["author"] = theme.Author;
        }

        root["colors"] = colors;
        root["appearance"] = new JsonObject
        {
            ["surfaceOpacity"] = a.SurfaceOpacity,
            ["cornerRadius"] = a.CornerRadius,
            ["density"] = a.Density,
            ["instrumentStroke"] = a.InstrumentStroke,
            ["glowIntensity"] = a.GlowIntensity,
            ["motionIntensity"] = a.MotionIntensity,
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Every palette colour with its file key, in file order.</summary>
    public static IEnumerable<(string Key, ThemeColor Color)> Colors(ThemePalette p)
    {
        ArgumentNullException.ThrowIfNull(p);
        yield return ("background", p.Background);
        yield return ("surface", p.Surface);
        yield return ("border", p.Border);
        yield return ("accent", p.Accent);
        yield return ("foreground", p.Foreground);
        yield return ("secondary", p.Secondary);
        yield return ("healthy", p.Healthy);
        yield return ("warning", p.Warning);
        yield return ("error", p.Error);
        yield return ("inset", p.Inset);
        yield return ("muted", p.Muted);
        yield return ("hover", p.Hover);
        yield return ("selection", p.Selection);
        yield return ("focus", p.Focus);
        yield return ("disabled", p.Disabled);
        yield return ("accentFill", p.AccentFill);
        yield return ("onAccent", p.OnAccent);
        yield return ("notice", p.Notice);
        yield return ("zone", p.Zone);
        yield return ("surfaceAlt", p.SurfaceAlt);
        yield return ("series1", p.Series1);
        yield return ("series2", p.Series2);
        yield return ("series3", p.Series3);
        yield return ("series4", p.Series4);
        yield return ("band24", p.Band24);
    }

    /// <summary>Readability rules every theme must meet (on the background and on the composited surface).</summary>
    public static IReadOnlyList<string> CheckContrast(ThemeDefinition theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        var p = theme.Palette;
        var surface = theme.CompositeSurface;
        var errors = new List<string>();
        void Need(string what, ThemeColor fg, ThemeColor bg, string on, double floor)
        {
            var ratio = ThemeColor.Contrast(fg, bg);
            if (ratio < floor)
            {
                errors.Add(string.Create(CultureInfo.InvariantCulture, $"{what} is not readable on {on} (contrast {ratio:0.0}:1, needs {floor:0.0}:1)."));
            }
        }

        Need("Foreground", p.Foreground, p.Background, "the background", TextContrast);
        Need("Foreground", p.Foreground, surface, "panels", TextContrast);
        Need("Secondary text", p.Secondary, surface, "panels", TextContrast);
        Need("Accent", p.Accent, surface, "panels", UiContrast);
        Need("Accent", p.Accent, p.Background, "the background", UiContrast);
        Need("Healthy", p.Healthy, surface, "panels", UiContrast);
        Need("Warning", p.Warning, surface, "panels", UiContrast);
        Need("Error", p.Error, surface, "panels", UiContrast);
        Need("Muted", p.Muted, surface, "panels", UiContrast);
        Need("Text on accent", p.OnAccent, p.AccentFill, "accent buttons", TextContrast);
        Need("Foreground", p.Foreground, p.Inset, "instruments", TextContrast);
        return errors;
    }

    /// <summary>The complete palette: given colours as they are, the others derived from them.</summary>
    public static ThemePalette Derive(IReadOnlyDictionary<string, ThemeColor> c)
    {
        ArgumentNullException.ThrowIfNull(c);
        var bg = c["background"];
        var surface = c["surface"];
        var fg = c["foreground"];
        var secondary = c["secondary"];
        var accent = c["accent"];
        var dark = bg.IsDark;
        ThemeColor Or(string key, Func<ThemeColor> derive) => c.TryGetValue(key, out var v) ? v : derive();
        var black = new ThemeColor(0, 0, 0);
        var white = new ThemeColor(255, 255, 255);
        var accentFill = Or("accentFill", () => ReadableFill(accent));
        var onAccent = Or("onAccent", () => Best(accentFill, white, new ThemeColor(0x0B, 0x16, 0x20)));
        return new ThemePalette
        {
            Background = bg,
            Surface = surface,
            Border = c["border"],
            Accent = accent,
            Foreground = fg,
            Secondary = secondary,
            Healthy = c["healthy"],
            Warning = c["warning"],
            Error = Or("error", () => dark ? new ThemeColor(0xF1, 0x7D, 0x7D) : new ThemeColor(0xB8, 0x3A, 0x46)),
            Inset = Or("inset", () => dark ? bg.Mix(black, 0.25) : surface),
            Muted = Or("muted", () => secondary.Mix(surface, 0.35)),
            Hover = Or("hover", () => surface.Mix(fg, 0.08)),
            Selection = Or("selection", () => surface.Mix(accent, 0.25)),
            Focus = Or("focus", () => accent),
            Disabled = Or("disabled", () => secondary.Mix(surface, 0.5)),
            AccentFill = accentFill,
            OnAccent = onAccent,
            Notice = Or("notice", () => surface.Mix(accent, 0.15)),
            Zone = Or("zone", () => bg.Mix(surface, 0.4)),
            SurfaceAlt = Or("surfaceAlt", () => surface.Mix(fg, 0.04)),
            Series1 = Or("series1", () => accent),
            Series2 = Or("series2", () => c["healthy"]),
            Series3 = Or("series3", () => dark ? new ThemeColor(0xC0, 0xA5, 0xEF) : new ThemeColor(0x73, 0x50, 0xB0)),
            Series4 = Or("series4", () => c["warning"]),
            Band24 = Or("band24", () => secondary.Mix(surface, 0.3)),
        };
    }

    /// <summary>The accent, darkened or lightened only as much as needed for white or near-black text to read on it.</summary>
    private static ThemeColor ReadableFill(ThemeColor accent)
    {
        var white = new ThemeColor(255, 255, 255);
        var ink = new ThemeColor(0x0B, 0x16, 0x20);
        var fill = accent;
        for (var i = 0; i < 20 && Math.Max(ThemeColor.Contrast(white, fill), ThemeColor.Contrast(ink, fill)) < TextContrast; i++)
        {
            fill = ThemeColor.Contrast(white, fill) >= ThemeColor.Contrast(ink, fill) ? fill.Mix(new ThemeColor(0, 0, 0), 0.08) : fill.Mix(white, 0.08);
        }

        return fill;
    }

    private static ThemeColor Best(ThemeColor on, ThemeColor a, ThemeColor b) =>
        ThemeColor.Contrast(a, on) >= ThemeColor.Contrast(b, on) ? a : b;

    private static string? Text(JsonObject root, string key, bool required, List<string> errors)
    {
        if (root[key] is null)
        {
            if (required)
            {
                errors.Add($"\"{key}\" is required.");
            }

            return null;
        }

        if (root[key] is not JsonValue v || !v.TryGetValue(out string? text))
        {
            errors.Add($"\"{key}\" must be text.");
            return null;
        }

        text = text.Trim();
        if (text.Length == 0 || text.Length > MaxNameLength || text.Any(char.IsControl))
        {
            errors.Add($"\"{key}\" must be 1 to {MaxNameLength} printable characters.");
            return null;
        }

        return text;
    }

    private static void Materialize(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (_, child) in o)
                {
                    Materialize(child);
                }

                break;
            case JsonArray a:
                foreach (var child in a)
                {
                    Materialize(child);
                }

                break;
        }
    }

    private static string Short(string text) => text.Length <= 60 ? text : text[..60] + "…";
}
