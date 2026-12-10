using System.Globalization;

namespace EvaPulse.Presentation.Workspace;

/// <summary>
/// r5.4.2-C — developer-only transparency prototype (not a product feature, no theme key, no UI control): when the
/// environment variable <see cref="Variable"/> holds an opacity between <see cref="Minimum"/> and <see cref="Maximum"/>
/// at start-up, a detached IP Navigator window is created as a per-pixel-alpha (layered) window whose panel surface uses
/// that opacity. Anything else (unset, empty, malformed, out of range) keeps every window opaque.
/// </summary>
public static class DevTransparency
{
    public const string Variable = "EVA_PULSE_DEV_WINDOW_OPACITY";
    public const double Minimum = 0.5;
    public const double Maximum = 0.99;

    /// <summary>The prototype opacity, or null (opaque, the default).</summary>
    public static double? Parse(string? value) =>
        double.TryParse(value?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var opacity)
        && double.IsFinite(opacity) && opacity >= Minimum && opacity <= Maximum
            ? opacity
            : null;

    /// <summary>Read once from the process environment.</summary>
    public static double? FromEnvironment() => Parse(Environment.GetEnvironmentVariable(Variable));
}
