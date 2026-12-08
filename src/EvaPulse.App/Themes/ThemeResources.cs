using System;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using EvaPulse.Presentation.Themes;

namespace EvaPulse.App.Themes;

/// <summary>
/// r5.3 — builds the WPF resource dictionary of a theme from <see cref="ThemeResourceMap"/> (the only list of theme keys),
/// so official and personal themes define exactly the same resources. Data only: colours, numbers, thicknesses.
/// </summary>
public static class ThemeResources
{
    /// <summary>Marks the theme dictionary among the application's merged dictionaries.</summary>
    public const string MarkerKey = "Theme.Name";

    public static ResourceDictionary Build(ThemeDefinition theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        var dictionary = new ResourceDictionary();
        var opacity = theme.Appearance.SurfaceOpacity;
        foreach (var resource in ThemeResourceMap.Resources)
        {
            var c = resource.Pick(theme.Palette);
            var color = Color.FromArgb(c.A, c.R, c.G, c.B);
            if (resource.IsColor)
            {
                dictionary[resource.Key] = color;
            }
            else
            {
                var brush = new SolidColorBrush(color) { Opacity = resource.OnSurface ? opacity : 1 };
                brush.Freeze();
                dictionary[resource.Key] = brush;
            }
        }

        var a = theme.Appearance;
        dictionary["Radius.Inset"] = new CornerRadius(a.CornerRadius);
        dictionary["Radius.Panel"] = new CornerRadius(Math.Min(12, a.CornerRadius + 2));
        dictionary["Spacing.Inset"] = new Thickness(Math.Round(10 * a.Density), Math.Round(8 * a.Density), Math.Round(10 * a.Density), Math.Round(8 * a.Density));
        dictionary["Instrument.ArcThickness"] = a.InstrumentStroke;
        dictionary["Glow.Opacity"] = a.GlowIntensity;
        dictionary["Motion.Intensity"] = a.MotionIntensity;
        dictionary["Surface.Opacity"] = opacity;
        dictionary[MarkerKey] = theme.Name;

        var missing = ThemeResourceMap.AllKeys.Where(k => !dictionary.Contains(k)).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException("Theme resources incomplete: " + string.Join(", ", missing));
        }

        return dictionary;
    }
}

/// <summary>
/// r5.3 — applies a theme to the running application: the new dictionary is built completely first (a failure changes
/// nothing), then swapped in one step on the UI thread; DynamicResource references follow at once, and bindings whose
/// converters pick theme colours and controls that draw in code are refreshed. Nothing else is touched (no view model,
/// probe, draft, lease, history or selection).
/// </summary>
public sealed class WpfThemeApplier : IThemeApplier
{
    private readonly Application _application;

    public WpfThemeApplier(Application application)
    {
        ArgumentNullException.ThrowIfNull(application);
        _application = application;
    }

    public void Apply(ThemeDefinition theme)
    {
        _application.Dispatcher.VerifyAccess();
        var next = ThemeResources.Build(theme); // may throw: nothing has changed yet
        var merged = _application.Resources.MergedDictionaries;
        var index = -1;
        for (var i = 0; i < merged.Count; i++)
        {
            if (merged[i].Contains(ThemeResources.MarkerKey))
            {
                index = i;
                break;
            }
        }

        if (index >= 0)
        {
            merged[index] = next;
        }
        else
        {
            merged.Insert(0, next);
        }

        Palette.Set(theme);
        foreach (Window window in _application.Windows)
        {
            ThemeRefresh.Refresh(window);
        }
    }
}

/// <summary>Re-evaluates bindings (converters choose theme colours) and redraws a window's elements after a theme change.</summary>
public static class ThemeRefresh
{
    public static void Refresh(DependencyObject root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var stack = new System.Collections.Generic.Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            var values = node.GetLocalValueEnumerator();
            while (values.MoveNext())
            {
                if (System.Windows.Data.BindingOperations.GetBindingExpressionBase(node, values.Current.Property) is { } binding)
                {
                    binding.UpdateTarget();
                }
            }

            if (node is UIElement element)
            {
                element.InvalidateVisual();
            }

            if (node is Visual or System.Windows.Media.Media3D.Visual3D)
            {
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                {
                    stack.Push(VisualTreeHelper.GetChild(node, i));
                }
            }
        }
    }
}
