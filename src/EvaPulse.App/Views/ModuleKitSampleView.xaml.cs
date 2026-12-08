using System.Windows.Controls;

namespace EvaPulse.App.Views;

/// <summary>6.5-r4 — view of the Module Kit example module (pure bindings).</summary>
public partial class ModuleKitSampleView : UserControl
{
    public ModuleKitSampleView()
    {
        InitializeComponent();
        WidgetMetricsProbe.Attach(this);
    }
}
