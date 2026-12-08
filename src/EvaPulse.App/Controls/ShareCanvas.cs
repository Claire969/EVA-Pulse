using System;
using System.Windows;
using System.Windows.Controls;

namespace EvaPulse.App.Controls;

/// <summary>
/// Phase 6.3: lays out children by shares of its own size (0..1), so the Dynamic Workspace zones and separators follow
/// any window size, splitter move or maximize without per-pixel state. A child with <see cref="ThicknessProperty"/>
/// set is a line: its zero dimension gets that thickness, centred on the line. <see cref="InsetProperty"/> leaves a gap
/// around a zone (room for the separators).
/// </summary>
public sealed class ShareCanvas : Panel
{
    public static readonly DependencyProperty XProperty = Attached(nameof(XProperty));
    public static readonly DependencyProperty YProperty = Attached(nameof(YProperty));
    public static readonly DependencyProperty WProperty = Attached(nameof(WProperty));
    public static readonly DependencyProperty HProperty = Attached(nameof(HProperty));
    public static readonly DependencyProperty ThicknessProperty = Attached(nameof(ThicknessProperty));
    public static readonly DependencyProperty InsetProperty = Attached(nameof(InsetProperty));

    private static DependencyProperty Attached(string fieldName) => DependencyProperty.RegisterAttached(
        fieldName[..^"Property".Length], typeof(double), typeof(ShareCanvas),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsParentArrange | FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    public static double GetX(DependencyObject o) => (double)o.GetValue(XProperty);

    public static void SetX(DependencyObject o, double value) => o.SetValue(XProperty, value);

    public static double GetY(DependencyObject o) => (double)o.GetValue(YProperty);

    public static void SetY(DependencyObject o, double value) => o.SetValue(YProperty, value);

    public static double GetW(DependencyObject o) => (double)o.GetValue(WProperty);

    public static void SetW(DependencyObject o, double value) => o.SetValue(WProperty, value);

    public static double GetH(DependencyObject o) => (double)o.GetValue(HProperty);

    public static void SetH(DependencyObject o, double value) => o.SetValue(HProperty, value);

    public static double GetThickness(DependencyObject o) => (double)o.GetValue(ThicknessProperty);

    public static void SetThickness(DependencyObject o, double value) => o.SetValue(ThicknessProperty, value);

    public static double GetInset(DependencyObject o) => (double)o.GetValue(InsetProperty);

    public static void SetInset(DependencyObject o, double value) => o.SetValue(InsetProperty, value);

    /// <summary>Pixel rectangle of a child for a panel size.</summary>
    internal static Rect RectFor(UIElement child, Size size)
    {
        double x = GetX(child) * size.Width, y = GetY(child) * size.Height;
        double w = Math.Max(0, GetW(child) * size.Width), h = Math.Max(0, GetH(child) * size.Height);
        var thickness = GetThickness(child);
        if (thickness > 0)
        {
            if (w <= 0.5)
            {
                x -= thickness / 2;
                w = thickness;
            }

            if (h <= 0.5)
            {
                y -= thickness / 2;
                h = thickness;
            }
        }

        var inset = GetInset(child);
        if (inset > 0)
        {
            x += inset;
            y += inset;
            w = Math.Max(0, w - (2 * inset));
            h = Math.Max(0, h - (2 * inset));
        }

        return new Rect(x, y, w, h);
    }

    private Size _arranged;
    private Size _measuredFor;

    /// <summary>
    /// Phase 6.3.1: inside a scroll viewer the available size is infinite. The canvas then asks for nothing (the area's
    /// MinWidth / MinHeight — what the content needs — decide the scroll extent) and measures its children at the size it
    /// was last arranged to, so no phantom 800 × 500 extent creates scroll bars or empty space.
    /// </summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        double Basis(double available, double arranged, double fallback) =>
            !double.IsInfinity(available) ? available : arranged > 0 ? arranged : fallback;

        var basis = new Size(Basis(availableSize.Width, _arranged.Width, 800), Basis(availableSize.Height, _arranged.Height, 500));
        _measuredFor = basis;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(RectFor(child, basis).Size);
        }

        return new Size(
            double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (finalSize != _arranged)
        {
            _arranged = finalSize;
            if (finalSize != _measuredFor)
            {
                InvalidateMeasure(); // children were measured for another size: one more pass with the real one
            }
        }

        foreach (UIElement child in InternalChildren)
        {
            child.Arrange(RectFor(child, finalSize));
        }

        return finalSize;
    }
}
