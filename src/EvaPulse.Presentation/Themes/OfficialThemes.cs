namespace EvaPulse.Presentation.Themes;

/// <summary>
/// r5.3 — the three official themes, written in the portable format and read through <see cref="ThemeFile"/> like any
/// personal theme (same validation and application path). Read-only: they can be applied, exported and duplicated.
/// </summary>
public static class OfficialThemes
{
    public const string UpperDeckId = "upper-deck";
    public const string ClearLabId = "clear-lab";
    public const string CrystalBlueId = "crystal-blue";

    /// <summary>Upper Deck (default, dark): the r5.2 palette, unchanged.</summary>
    public const string UpperDeckJson = """
        {
          "schemaVersion": 1,
          "name": "Upper Deck",
          "author": "Clearcomputing",
          "colors": {
            "background": "#101820", "surface": "#1B2733", "border": "#344454", "accent": "#55CBD8",
            "foreground": "#F3F7FA", "secondary": "#A8BACB", "healthy": "#71D9A0", "warning": "#E8B45E",
            "error": "#F17D7D", "inset": "#0C131B", "muted": "#6B7C8C", "hover": "#273645", "notice": "#1D3A45",
            "zone": "#14202A", "surfaceAlt": "#1F2C38", "series3": "#C0A5EF", "band24": "#5B6E82"
          },
          "appearance": { "surfaceOpacity": 1, "cornerRadius": 6, "density": 1, "instrumentStroke": 6, "glowIntensity": 0.35, "motionIntensity": 1 }
        }
        """;

    /// <summary>Clear Lab (light, neutral).</summary>
    public const string ClearLabJson = """
        {
          "schemaVersion": 1,
          "name": "Clear Lab",
          "author": "Clearcomputing",
          "colors": {
            "background": "#EDF1F5", "surface": "#FFFFFF", "border": "#CDD7E0", "accent": "#176D91",
            "foreground": "#263746", "secondary": "#536576", "healthy": "#278665", "warning": "#AD7623",
            "error": "#B83A46", "inset": "#F6F8FA", "muted": "#6E7E8C", "series3": "#7350B0", "band24": "#7D8C99"
          },
          "appearance": { "surfaceOpacity": 1, "cornerRadius": 6, "density": 1, "instrumentStroke": 6, "glowIntensity": 0.15, "motionIntensity": 1 }
        }
        """;

    /// <summary>Crystal Blue (light glacier blue, restrained translucent panels).</summary>
    public const string CrystalBlueJson = """
        {
          "schemaVersion": 1,
          "name": "Crystal Blue",
          "author": "Clearcomputing",
          "colors": {
            "background": "#BBD9EB", "surface": "#E5F3FA", "border": "#97BED6", "accent": "#327FA8",
            "foreground": "#194A6B", "secondary": "#3A6380", "healthy": "#278665", "warning": "#8A5A10",
            "error": "#A93442", "inset": "#EEF7FC", "muted": "#5F7F94", "series3": "#6A4AA8", "band24": "#6F8FA5"
          },
          "appearance": { "surfaceOpacity": 0.9, "cornerRadius": 8, "density": 1, "instrumentStroke": 5, "glowIntensity": 0.25, "motionIntensity": 1 }
        }
        """;

    private static readonly Lazy<IReadOnlyList<ThemeDefinition>> LazyAll = new(() =>
    [
        Load(UpperDeckId, UpperDeckJson),
        Load(ClearLabId, ClearLabJson),
        Load(CrystalBlueId, CrystalBlueJson),
    ]);

    /// <summary>The official collection, in display order.</summary>
    public static IReadOnlyList<ThemeDefinition> All => LazyAll.Value;

    /// <summary>The default theme (old or missing settings).</summary>
    public static ThemeDefinition UpperDeck => All[0];

    private static ThemeDefinition Load(string id, string json)
    {
        var result = ThemeFile.Parse(json, id, official: true);
        return result.Theme ?? throw new InvalidOperationException($"Official theme {id} is invalid: {string.Join(" ", result.Errors)}");
    }
}
