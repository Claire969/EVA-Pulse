namespace EvaPulse.Presentation.Themes;

/// <summary>
/// r5.3 — the complete semantic palette of a theme. Only the first eight colours are required in a theme file; the
/// others are derived from them when absent (see <see cref="ThemeFile"/>). Status colours (healthy / warning / error)
/// grade a state; series colours identify a measurement; neither is reused for the other, and no state relies on colour
/// alone (shapes and words carry it too).
/// </summary>
public sealed record ThemePalette
{
    public required ThemeColor Background { get; init; }

    public required ThemeColor Surface { get; init; }

    public required ThemeColor Border { get; init; }

    public required ThemeColor Accent { get; init; }

    public required ThemeColor Foreground { get; init; }

    public required ThemeColor Secondary { get; init; }

    public required ThemeColor Healthy { get; init; }

    public required ThemeColor Warning { get; init; }

    public required ThemeColor Error { get; init; }

    /// <summary>Instrument / chart background ("graph").</summary>
    public required ThemeColor Inset { get; init; }

    /// <summary>Stale / unavailable / closed (never "current").</summary>
    public required ThemeColor Muted { get; init; }

    public required ThemeColor Hover { get; init; }

    public required ThemeColor Selection { get; init; }

    public required ThemeColor Focus { get; init; }

    public required ThemeColor Disabled { get; init; }

    /// <summary>Filled accent areas (primary buttons, badges): the accent adjusted so that <see cref="OnAccent"/> reads on it.</summary>
    public required ThemeColor AccentFill { get; init; }

    /// <summary>Text on <see cref="AccentFill"/>.</summary>
    public required ThemeColor OnAccent { get; init; }

    /// <summary>Notice band (e.g. "access point changed").</summary>
    public required ThemeColor Notice { get; init; }

    /// <summary>Empty Workspace zone.</summary>
    public required ThemeColor Zone { get; init; }

    /// <summary>Alternating rows.</summary>
    public required ThemeColor SurfaceAlt { get; init; }

    public required ThemeColor Series1 { get; init; }

    public required ThemeColor Series2 { get; init; }

    public required ThemeColor Series3 { get; init; }

    public required ThemeColor Series4 { get; init; }

    /// <summary>2.4 GHz band badge.</summary>
    public required ThemeColor Band24 { get; init; }
}

/// <summary>r5.3 — bounded appearance values of a theme (ranges in <see cref="ThemeFile"/>). No typography in schema 1.</summary>
public sealed record ThemeAppearance
{
    public static ThemeAppearance Default { get; } = new();

    /// <summary>Opacity of panels over the background (0.6 … 1): an inexpensive composited translucency, never a blur.</summary>
    public double SurfaceOpacity { get; init; } = 1;

    /// <summary>Corner radius of panels (0 … 12 DIPs).</summary>
    public double CornerRadius { get; init; } = 6;

    /// <summary>Spacing scale inside panels (0.85 … 1.2). Never changes module minimum sizes or the saved layout.</summary>
    public double Density { get; init; } = 1;

    /// <summary>Stroke of instrument arcs (2 … 10 DIPs).</summary>
    public double InstrumentStroke { get; init; } = 6;

    /// <summary>Glow of active icons and satellites (0 … 1).</summary>
    public double GlowIntensity { get; init; } = 0.35;

    /// <summary>Decorative motion (0 = still … 1). Windows reduced-motion settings always win.</summary>
    public double MotionIntensity { get; init; } = 1;
}

/// <summary>r5.3 — a validated, immutable theme (official or personal). Built only by <see cref="ThemeFile"/>.</summary>
public sealed record ThemeDefinition
{
    /// <summary>Stable id: "upper-deck", "clear-lab", "crystal-blue", or "custom-&lt;guid&gt;" (generated, never from a file).</summary>
    public required string Id { get; init; }

    public required string Name { get; init; }

    public string? Author { get; init; }

    public bool IsOfficial { get; init; }

    public required ThemePalette Palette { get; init; }

    public required ThemeAppearance Appearance { get; init; }

    /// <summary>
    /// r5.4: the colour keys the theme states itself (required ones always; optional ones only when overridden). The
    /// others are derived from the required colours and follow them when they change in the editor. Files keep exactly
    /// these keys.
    /// </summary>
    public IReadOnlySet<string> ExplicitColors { get; init; } = new HashSet<string>(ThemeFile.RequiredColors.Concat(ThemeFile.OptionalColors), StringComparer.Ordinal);

    /// <summary>The surface as seen over the background (validation and previews).</summary>
    public ThemeColor CompositeSurface => Palette.Surface.Over(Palette.Background, Appearance.SurfaceOpacity);
}
