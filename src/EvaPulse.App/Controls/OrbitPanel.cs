using System;
using System.Windows;
using System.Windows.Controls;

namespace EvaPulse.App.Controls;

/// <summary>
/// r5.2 — places its children evenly on a circle around the centre (the Probe Launcher constellation). Layout only: no
/// animation, no timer. The first child starts at the top; children keep their own desired size.
/// </summary>
public sealed class OrbitPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }

        var width = double.IsInfinity(availableSize.Width) ? 220 : availableSize.Width;
        var height = double.IsInfinity(availableSize.Height) ? Math.Min(width, 220) : availableSize.Height;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var count = InternalChildren.Count;
        var center = new Point(finalSize.Width / 2, finalSize.Height / 2);
        var largest = 0.0;
        foreach (UIElement child in InternalChildren)
        {
            largest = Math.Max(largest, Math.Max(child.DesiredSize.Width, child.DesiredSize.Height));
        }

        var radius = Math.Max(0, (Math.Min(finalSize.Width, finalSize.Height) / 2) - (largest / 2) - 2);
        for (var i = 0; i < count; i++)
        {
            var child = InternalChildren[i];
            var angle = (-90 + (360.0 * i / Math.Max(1, count))) * Math.PI / 180;
            var x = center.X + (radius * Math.Cos(angle)) - (child.DesiredSize.Width / 2);
            var y = center.Y + (radius * Math.Sin(angle)) - (child.DesiredSize.Height / 2);
            child.Arrange(new Rect(new Point(x, y), child.DesiredSize));
        }

        return finalSize;
    }
}
