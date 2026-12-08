using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Probes;

/// <summary>
/// Phase 6.4.1 — Probe Launcher: the optional compact supervision widget of Pulse Core (one instance). It uses the
/// common widget conventions (header grip, More, Minimize, Pin, Close; one window, hidden not destroyed) and floats on
/// its own: Workspace docking is not offered for it in this phase. Opening, hiding, minimising or closing it is
/// presentation only: it never creates a probe or changes a subscription, and Pulse Core keeps running without it.
/// Hidden by default at every launch; its window bounds and pin are remembered.
/// </summary>
public sealed class ProbeLauncherViewModel : HostedModule
{
    private DockZone _zone = DockZone.Right;

    public ProbeLauncherViewModel(ProbeMonitorViewModel monitor)
    {
        Monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
        PauseAllCommand = monitor.TogglePauseAllCommand;
        OpenManagerCommand = monitor.OpenManagerCommand;
    }

    public const string ModuleId = "probeLauncher";

    public override string Id => ModuleId;

    public override string TypeId => ModuleId;

    public override string Title => "Probe Launcher";

    /// <summary>Not used for placement (window-only widget); kept for the common module contract.</summary>
    public override DockZone Zone
    {
        get => _zone;
        set => _zone = value;
    }

    /// <summary>The shared read model (rows, summary, commands).</summary>
    public ProbeMonitorViewModel Monitor { get; }

    public RelayCommand PauseAllCommand { get; }

    public RelayCommand OpenManagerCommand { get; }

    protected override bool SupportsDocking => false;

    protected override WidgetMetrics DeclaredMetrics => new(300, 160, 360, 260);
}
