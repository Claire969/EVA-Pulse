using System.Windows.Controls;

namespace EvaPulse.App.Views;

/// <summary>r5.3 — view of the Theme Gallery module (pure bindings).</summary>
public partial class ThemeGalleryView : UserControl
{
    public ThemeGalleryView()
    {
        InitializeComponent();
        WidgetMetricsProbe.Attach(this);
    }
}
