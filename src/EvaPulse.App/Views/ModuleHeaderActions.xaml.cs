using System.Windows;
using System.Windows.Controls;

namespace EvaPulse.App.Views;

/// <summary>Standard header actions of an instrument (Phase 6.2.2). Pure bindings; see the XAML.</summary>
public partial class ModuleHeaderActions : UserControl
{
    public ModuleHeaderActions()
    {
        InitializeComponent();
    }

    /// <summary>Anchor for the module's own settings menu.</summary>
    public FrameworkElement SettingsAnchor => SettingsButton;
}
