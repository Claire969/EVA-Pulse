using System.Windows.Controls;

namespace EvaPulse.App.Views;

/// <summary>
/// Phase 6.5-m1 — Pulsator view. Pure presentation: never starts, stops or changes monitoring by itself. Header, grip and
/// More menu (Play / Pause / Stop): <see cref="ModuleShellHeader"/> (6.5-r2).
/// </summary>
public partial class PulsatorView : UserControl
{
    public PulsatorView()
    {
        InitializeComponent();
    }
}
