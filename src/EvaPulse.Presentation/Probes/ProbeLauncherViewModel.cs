using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Probes;

/// <summary>
/// Phase 6.4.1 — Probe Launcher: the optional compact supervision widget of Pulse Core (one instance). It uses the
/// common widget conventions (header grip, More, Minimize, Pin, Close; one window, hidden not destroyed). 6.5-r3: it can
/// be docked in a Workspace zone through the common hosting path, like any module. Opening, hiding, minimising or closing it is
/// presentation only: it never creates a probe or changes a subscription, and Pulse Core keeps running without it.
/// Closed at every launch; its placement (zone, window bounds, pin) is remembered.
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

    /// <summary>Remembered Workspace zone (6.5-r3: dockable).</summary>
    public override DockZone Zone
    {
        get => _zone;
        set => _zone = value;
    }

    /// <summary>The shared read model (rows, summary, commands).</summary>
    public ProbeMonitorViewModel Monitor { get; }

    public RelayCommand PauseAllCommand { get; }

    public RelayCommand OpenManagerCommand { get; }

    protected override WidgetMetrics DeclaredMetrics => new(300, 160, 360, 260);

    /// <summary>r5.2: Simple (Pulse Core and its constellation) / Advanced (the technical stream list).</summary>
    public override bool SupportsPresentationModes => true;

    /// <summary>r5.4.1: the Launcher's window is resizable on both axes (the constellation and the list use the room).</summary>
    public override ModuleSizing Sizing { get; } = new(StretchHeight: true);
}
