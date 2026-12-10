using EvaPulse.Presentation.IpConfig;

namespace EvaPulse.Presentation.Workspace;

/// <summary>
/// r5.4.2: the size rules of a detached module window, kept pure so they can be tested (the WPF host applies them).
/// </summary>
public static class DetachedWindowFit
{
    /// <summary>
    /// Minimum window width: the module's useful minimum plus the window frame, never below the chassis floor and never
    /// wider than the monitor's work area (a module is not scrolled across: below its minimum the right side was cut off).
    /// </summary>
    public static double MinWidth(double chassisMinWidth, WidgetMetrics metrics, double frameWidth, double workAreaWidth) =>
        Math.Min(Math.Max(chassisMinWidth, metrics.MinWidth + frameWidth), Math.Max(chassisMinWidth, workAreaWidth));

    /// <summary>
    /// Normalizes saved bounds before they are restored: the width is clamped to [min, max]; a stretch-height module
    /// keeps a saved height inside [min, work area] (a smaller one is raised to the minimum, a larger one lowered to the
    /// work area); a content-fit module returns no height (its height always follows its content).
    /// </summary>
    public static (double Width, double? Height) Restore(WindowBounds saved, ModuleSizing sizing, double minWidth, double maxWidth,
                                                        double minHeight, double workAreaHeight)
    {
        var max = Math.Max(minWidth, double.IsFinite(maxWidth) ? maxWidth : double.MaxValue);
        var width = Math.Clamp(double.IsFinite(saved.Width) ? saved.Width : minWidth, minWidth, max);
        if (!sizing.StretchHeight)
        {
            return (width, null);
        }

        var height = double.IsFinite(saved.Height) ? saved.Height : minHeight;
        return (width, Math.Clamp(height, minHeight, Math.Max(minHeight, workAreaHeight)));
    }
}
