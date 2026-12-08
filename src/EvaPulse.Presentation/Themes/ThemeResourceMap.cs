namespace EvaPulse.Presentation.Themes;

/// <summary>One resource of the applied theme: a WPF key and the palette colour it carries (as a Color or a brush).</summary>
/// <param name="Key">Resource key used by views (DynamicResource).</param>
/// <param name="IsColor">A Color resource (else a SolidColorBrush).</param>
/// <param name="Pick">The palette colour.</param>
/// <param name="OnSurface">A panel brush: drawn with the theme's surface opacity.</param>
public sealed record ThemeResource(string Key, bool IsColor, Func<ThemePalette, ThemeColor> Pick, bool OnSurface = false);

/// <summary>
/// r5.3 — every colour resource views may use, with the palette colour behind it. The application builds the applied
/// theme dictionary from this list only, so every theme (official or personal) defines exactly the same keys. Legacy
/// keys (BackgroundBrush, CyanBrush, DockAccent…) are kept as aliases of semantic tokens so no view needed a rewrite of
/// its meaning. Appearance resources are listed in <see cref="AppearanceKeys"/>.
/// </summary>
public static class ThemeResourceMap
{
    public static readonly IReadOnlyList<ThemeResource> Resources = Build();

    /// <summary>Non-colour resources of a theme (geometry and intensity), built from <see cref="ThemeAppearance"/>.</summary>
    public static readonly IReadOnlyList<string> AppearanceKeys =
        ["Radius.Inset", "Radius.Panel", "Spacing.Inset", "Instrument.ArcThickness", "Glow.Opacity", "Motion.Intensity", "Surface.Opacity", "Theme.Name"];

    /// <summary>All keys a theme dictionary defines.</summary>
    public static IEnumerable<string> AllKeys => Resources.Select(r => r.Key).Concat(AppearanceKeys);

    private static List<ThemeResource> Build()
    {
        var list = new List<ThemeResource>();
        void Token(string key, Func<ThemePalette, ThemeColor> pick, bool onSurface = false)
        {
            list.Add(new ThemeResource(key, false, pick, onSurface));
            list.Add(new ThemeResource(key + "Color", true, pick));
        }

        void Alias(string key, Func<ThemePalette, ThemeColor> pick, bool onSurface = false) => list.Add(new ThemeResource(key, false, pick, onSurface));

        void AliasColor(string key, Func<ThemePalette, ThemeColor> pick) => list.Add(new ThemeResource(key, true, pick));

        // Semantic tokens (r5.2 names kept): brush "X" and colour "XColor".
        Token("Deck.Background", p => p.Background);
        Token("Deck.Surface", p => p.Surface, onSurface: true);
        Token("Deck.Inset", p => p.Inset);
        Token("Deck.Border", p => p.Border);
        Token("Deck.Accent", p => p.Accent);
        Token("Deck.Foreground", p => p.Foreground);
        Token("Deck.Secondary", p => p.Secondary);
        Token("Deck.Muted", p => p.Muted);
        Token("Deck.Hover", p => p.Hover);
        Token("Deck.Selection", p => p.Selection);
        Token("Deck.Focus", p => p.Focus);
        Token("Deck.Disabled", p => p.Disabled);
        Token("Deck.AccentFill", p => p.AccentFill);
        Token("Deck.OnAccent", p => p.OnAccent);
        Token("Deck.Notice", p => p.Notice);
        Token("Deck.Zone", p => p.Zone);
        Token("Deck.SurfaceAlt", p => p.SurfaceAlt);
        Token("Status.Healthy", p => p.Healthy);
        Token("Status.Warning", p => p.Warning);
        Token("Status.Error", p => p.Error);
        Token("Series.1", p => p.Series1);
        Token("Series.2", p => p.Series2);
        Token("Series.3", p => p.Series3);
        Token("Series.4", p => p.Series4);
        Token("Band.24", p => p.Band24);
        Alias("Instrument.Track", p => p.Border.WithAlpha(0.55));

        // Legacy keys (pre-r5.3 views), now aliases of the tokens above.
        AliasColor("BackgroundColor", p => p.Background);
        AliasColor("PanelColor", p => p.Surface);
        AliasColor("SecondaryColor", p => p.Hover);
        AliasColor("BorderColor", p => p.Border);
        AliasColor("CyanColor", p => p.Accent);
        AliasColor("TextColor", p => p.Foreground);
        AliasColor("TextSecondaryColor", p => p.Secondary);
        Alias("BackgroundBrush", p => p.Background);
        Alias("PanelBrush", p => p.Surface, onSurface: true);
        Alias("SecondaryBrush", p => p.Hover);
        Alias("BorderBrush", p => p.Border);
        Alias("CyanBrush", p => p.Accent);
        Alias("TextBrush", p => p.Foreground);
        Alias("TextSecondaryBrush", p => p.Secondary);
        Alias("GreenBrush", p => p.Healthy);
        Alias("PurpleBrush", p => p.Series3);
        Alias("WarningBrush", p => p.Warning);
        Alias("ErrorBrush", p => p.Error);
        Alias("StaleBrush", p => p.Muted);
        Alias("DockShell", p => p.Background);
        Alias("DockTile", p => p.Surface);
        Alias("DockHover", p => p.Hover);
        Alias("DockBorder", p => p.Border);
        Alias("DockAccent", p => p.Accent);
        Alias("DockText", p => p.Foreground);
        Alias("DockTextSecondary", p => p.Secondary);
        Alias("DockActive", p => p.Healthy);
        Alias("ProbePanel", p => p.Background);
        Alias("ProbeTile", p => p.Surface, onSurface: true);
        Alias("ProbeBorder", p => p.Border);
        Alias("ProbeCyan", p => p.Accent);
        Alias("PulsePanel", p => p.Background);
        Alias("PulseTile", p => p.Surface, onSurface: true);
        Alias("PulseBorder", p => p.Border);
        Alias("SlotGateway", p => p.Series2);
        Alias("SlotUpstream", p => p.Series4);
        Alias("SlotInternet", p => p.Series1);
        return list;
    }
}
