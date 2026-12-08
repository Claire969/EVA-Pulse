namespace EvaPulse.Presentation.Themes;

/// <summary>Editor description of a colour key of schema 1.</summary>
public sealed record ThemeColorField(string Key, string Label, string Group, string Uses);

/// <summary>Editor description of an appearance key of schema 1 (range from <see cref="ThemeFile.AppearanceRanges"/>).</summary>
public sealed record ThemeAppearanceField(string Key, string Label, string Unit, double Step, string Uses);

/// <summary>
/// r5.4 — what the Space Shipyard editor offers: exactly the colour and appearance keys of schema 1, with words for the
/// user. One list (checked against the format by tests), so the editor cannot offer a key the format does not know.
/// </summary>
public static class ThemeFields
{
    public static readonly IReadOnlyList<ThemeColorField> Colors =
    [
        new("background", "Background", "Surfaces", "Windows, Dock and Workspace behind every panel"),
        new("surface", "Panels", "Surfaces", "Module panels and cards (with the panel opacity)"),
        new("inset", "Instruments", "Surfaces", "Inside instruments: charts, Simple insets, previews"),
        new("zone", "Empty zone", "Surfaces", "Empty Workspace zones"),
        new("surfaceAlt", "Alternating rows", "Surfaces", "Every other row in lists (AP History)"),
        new("hover", "Hover", "Surfaces", "Background under the pointer (buttons, Dock icons, cards)"),
        new("selection", "Selection", "Surfaces", "Selected items"),
        new("border", "Borders", "Lines", "Panel borders, separators, instrument tracks"),
        new("muted", "Muted / orbit tracks", "Lines", "Stale or closed marks, hidden Dock icons, Probe Launcher orbit tracks"),
        new("foreground", "Text", "Text", "Main text and values"),
        new("secondary", "Secondary text", "Text", "Captions, labels, help lines"),
        new("disabled", "Disabled", "Text", "Unavailable controls"),
        new("accent", "Accent", "Accent", "Icons, selection, the dial, shown Dock icons and their glow"),
        new("accentFill", "Accent fill", "Accent", "Filled buttons and badges (adjusted for readable text)"),
        new("onAccent", "Text on accent", "Accent", "Text on filled buttons and badges"),
        new("focus", "Keyboard focus", "Accent", "Focus rings"),
        new("notice", "Notice band", "Accent", "Temporary notices (access point changed)"),
        new("healthy", "Healthy", "Status", "Good state: reachable, connected, monitoring"),
        new("warning", "Warning", "Status", "Degraded or estimated values"),
        new("error", "Error", "Status", "Failures, invalid values"),
        new("series1", "Series 1 — gateway", "Series", "Chart series: gateway / Internet slot of Pulsator"),
        new("series2", "Series 2 — Internet", "Series", "Chart series: Internet / gateway slot of Pulsator"),
        new("series3", "Series 3 — DNS", "Series", "Chart series: DNS; 6 GHz badge"),
        new("series4", "Series 4 — upstream", "Series", "Chart series: upstream slot of Pulsator"),
        new("band24", "2.4 GHz badge", "Series", "Band badge of WiFi Comms"),
    ];

    public static readonly IReadOnlyList<ThemeAppearanceField> Appearance =
    [
        new("surfaceOpacity", "Panel opacity", "%", 0.01, "Panels let the background show through (composited, no blur)"),
        new("cornerRadius", "Corner radius", "DIP", 1, "Rounding of Simple insets, cards and Gallery previews"),
        new("density", "Inner spacing", "×", 0.01, "Padding inside Simple panels (never module sizes or the layout)"),
        new("instrumentStroke", "Instrument stroke", "DIP", 0.5, "Thickness of the WiFi Comms dial arc"),
        new("glowIntensity", "Glow", "%", 0.01, "Glow of shown Dock icons"),
        new("motionIntensity", "Motion", "%", 0.01, "Orbit rotation pace (0 = still); Windows animation settings win"),
    ];
}
