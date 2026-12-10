using System.Collections.ObjectModel;
using EvaPulse.Presentation.IpConfig;

namespace EvaPulse.Presentation.Workspace;

/// <summary>A tile of the module palette in the application bar.</summary>
public sealed class ModuleTile : ObservableObject
{
    private bool _isAvailable;

    internal ModuleTile(string id, string name, Action place)
    {
        Id = id;
        Name = name;
        PlaceCommand = new RelayCommand(place, () => IsAvailable);
    }

    public string Id { get; }

    public string Name { get; }

    /// <summary>False while the module is already in the workspace (no duplicates).</summary>
    public bool IsAvailable
    {
        get => _isAvailable;
        internal set
        {
            if (SetProperty(ref _isAvailable, value))
            {
                OnPropertyChanged(nameof(ToolTip));
                PlaceCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private string? _hint;

    public string ToolTip => _hint ?? (IsAvailable
        ? $"{Name} — click to add it, or drag it to a workspace zone"
        : $"{Name} — already in the workspace (use its ✕ to hide it)");

    /// <summary>Replaces the automatic tooltip (IP Configuration: which adapter a click would add).</summary>
    public void SetHint(string? hint)
    {
        _hint = hint;
        OnPropertyChanged(nameof(ToolTip));
    }

    /// <summary>Click / Enter: adds the module to its last zone.</summary>
    public RelayCommand PlaceCommand { get; }
}

/// <summary>Phase 6.3: one "Move to" entry of a module menu.</summary>
public sealed class ZoneChoice
{
    internal ZoneChoice(DockZone zone, string label, bool isCurrent, Action move)
    {
        Zone = zone;
        Label = label;
        IsCurrent = isCurrent;
        Command = new RelayCommand(move, () => !isCurrent);
    }

    public DockZone Zone { get; }

    /// <summary>"Zone 2 — top right".</summary>
    public string Label { get; }

    /// <summary>The module is docked in this zone (entry checked and disabled).</summary>
    public bool IsCurrent { get; }

    public RelayCommand Command { get; }
}

/// <summary>Phase 6.3: one zone of the Dynamic Workspace, as shown (rectangle in shares and its stacked modules).</summary>
public sealed class WorkspaceZone : ObservableObject
{
    private ZoneRect _rect;
    private string _label = string.Empty;
    private bool _isTarget;

    internal WorkspaceZone(DockZone zone) => Zone = zone;

    public DockZone Zone { get; }

    /// <summary>Docked modules, top to bottom (each at most once in the whole workspace).</summary>
    public ObservableCollection<object> Modules { get; } = [];

    public ZoneRect Rect
    {
        get => _rect;
        internal set
        {
            if (SetProperty(ref _rect, value))
            {
                OnPropertyChanged(nameof(X));
                OnPropertyChanged(nameof(Y));
                OnPropertyChanged(nameof(Width));
                OnPropertyChanged(nameof(Height));
            }
        }
    }

    public double X => _rect.X;

    public double Y => _rect.Y;

    public double Width => _rect.Width;

    public double Height => _rect.Height;

    /// <summary>"Zone 1 — top left" (reading order of the current topology).</summary>
    public string Label { get => _label; internal set => SetProperty(ref _label, value); }

    private double _contentMinWidth;

    /// <summary>
    /// r5.4 (bounded Workspace): the widest minimum width of the modules docked here (DIPs, without zone chrome). When the
    /// zone is narrower, its content keeps this width and scrolls horizontally inside the zone — the Workspace never grows.
    /// </summary>
    public double ContentMinWidth { get => _contentMinWidth; internal set => SetProperty(ref _contentMinWidth, value); }

    /// <summary>Highlighted as the drop / dock target of a drag in progress.</summary>
    public bool IsTarget { get => _isTarget; set => SetProperty(ref _isTarget, value); }

    private bool _isMergeVictim;

    /// <summary>Phase 6.3.1: this zone would disappear if the merge offered by the drag is released.</summary>
    public bool IsMergeVictim { get => _isMergeVictim; set => SetProperty(ref _isMergeVictim, value); }
}

/// <summary>Phase 6.3.1: drag preview line of a separator (shares).</summary>
/// <param name="Axis">Direction.</param>
/// <param name="Position">Where the separator would go (or the merge target's position).</param>
/// <param name="Start">Low end of the line.</param>
/// <param name="End">High end of the line.</param>
/// <param name="Blocked">The pointer is beyond the legal range (resize) or the merge is refused.</param>
/// <param name="Merge">The release would merge with the separator at <paramref name="Position"/>.</param>
public sealed record SeparatorGhost(SeparatorAxis Axis, double Position, double Start, double End, bool Blocked, bool Merge)
{
    public bool IsHorizontal => Axis == SeparatorAxis.Horizontal;

    /// <summary>
    /// Phase 6.3.2-a1: the ghost is snapped onto a collinear segment across a perpendicular separator (alignment only;
    /// a plain release aligns, Shift + release welds). Null when not aligning.
    /// </summary>
    public DockJunction? Junction { get; init; }

    public bool IsAligning => Junction is not null;
}

/// <summary>Phase 6.3: a separator as shown in Edit layout (handle to resize or remove).</summary>
public sealed class SeparatorHandle : ObservableObject
{
    private SeparatorSegment _segment;

    internal SeparatorHandle(SeparatorSegment segment) => _segment = segment;

    public int Id => _segment.Separator.Id;

    public SeparatorAxis Axis => _segment.Separator.Axis;

    public bool IsHorizontal => Axis == SeparatorAxis.Horizontal;

    /// <summary>Fixed coordinate (share): Y for horizontal, X for vertical.</summary>
    public double Position => _segment.Separator.Position;

    /// <summary>Low end (share) along the line.</summary>
    public double Start => _segment.Start;

    /// <summary>High end (share) along the line.</summary>
    public double End => _segment.End;

    /// <summary>Bounding box of the line (shares; zero width or height — the view gives it a thickness).</summary>
    public double X => IsHorizontal ? Start : Position;

    public double Y => IsHorizontal ? Position : Start;

    public double Width => IsHorizontal ? End - Start : 0;

    public double Height => IsHorizontal ? 0 : End - Start;

    public string AutomationName => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"{(IsHorizontal ? "Horizontal" : "Vertical")} separator {Id} at {Position:P0}");

    internal SeparatorSegment Segment
    {
        get => _segment;
        set
        {
            _segment = value;
            OnPropertyChanged(string.Empty); // every derived property
        }
    }
}

/// <summary>Phase 6.3: Edit layout tool.</summary>
public enum LayoutTool
{
    /// <summary>Drag a separator to resize (arrow keys on a focused separator).</summary>
    Resize,

    /// <summary>Pencil: drag to draw a separator.</summary>
    Draw,

    /// <summary>Eraser: click a separator to remove it.</summary>
    Erase,
}

/// <summary>A module that can be placed in the workspace (Access Point, IP Configuration…).</summary>
public interface IWorkspaceModule
{
    string Id { get; }

    string Title { get; }

    /// <summary>Zone the module is in (set by the workspace).</summary>
    DockZone Zone { get; set; }

    /// <summary>"Move to" menu.</summary>
    event EventHandler<DockZone>? MoveRequested;

    /// <summary>✕ on the module.</summary>
    event EventHandler? HideRequested;
}

/// <summary>
/// The modular workspace (Phase 6.3 Dynamic Workspace): zones drawn by the user (rectangular partition, see
/// <see cref="DockTopology"/>) holding stacked modules, and the module palette. Modules: 01 Access Point, 02 IP
/// Configuration instances. Layout changes are saved separately from the monitoring settings and never restart probes,
/// write network settings or open closed modules. Hiding a module never stops monitoring.
/// </summary>
public sealed class WorkspaceViewModel : ObservableObject
{
    private WorkspaceLayout _layout;
    private bool _isPlacing;
    private bool _isEditingLayout;

    public WorkspaceViewModel(WorkspaceLayout layout, AccessPointModuleViewModel accessPoint)
        : this(layout, accessPoint, ipModules: false)
    {
    }

    /// <param name="layout">Saved layout.</param>
    /// <param name="accessPoint">Module 01 (single instance).</param>
    /// <param name="ipModules">Offer Module 02 — IP Configuration (multiple instances) in the palette.</param>
    public WorkspaceViewModel(WorkspaceLayout layout, AccessPointModuleViewModel accessPoint, bool ipModules)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(accessPoint);
        _layout = layout.Clamped();
        AccessPoint = accessPoint;
        accessPoint.OptionsChanged += (_, _) => Update(_layout with
        {
            AccessPointStyle = accessPoint.Style,
            AccessPointSound = accessPoint.SoundEnabled,
            AccessPointRefreshSeconds = accessPoint.RefreshSeconds,
            AccessPointAdapterId = accessPoint.SourceAdapterId,
        });
        accessPoint.MoveRequested += (_, zone) => Move(accessPoint.Id, zone);
        accessPoint.MetricsChanged += OnMetricsChanged;
        accessPoint.HideRequested += (_, _) => Hide(accessPoint.Id);

        // Phase 6.2.2: Access Point placement (docked / floating, pin, window) follows the layout and is saved with it.
        // Phase 6.3.2-a1: one presentation (docked / window / hidden, recalled, minimised), whatever the shell mode.
        accessPoint.ApplyWindowState(_layout.AccessPointWindowState); // 6.5-r2: the common window contract
        accessPoint.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == HostedModule.PresentationProperty && _layout.AccessPointVisible
                && (accessPoint.IsFloating != _layout.AccessPointFloating || accessPoint.IsRecalled != _layout.AccessPointRecalled
                    || accessPoint.IsHidden != _layout.AccessPointHidden || accessPoint.IsMinimized != _layout.AccessPointMinimized))
            {
                Update(_layout with
                {
                    AccessPointFloating = accessPoint.IsFloating,
                    AccessPointRecalled = accessPoint.IsRecalled,
                    AccessPointHidden = accessPoint.IsHidden,
                    AccessPointMinimized = accessPoint.IsMinimized,
                });
                Place();
            }
            else if (e.PropertyName == nameof(HostedModule.IsPinned) && accessPoint.IsPinned != _layout.AccessPointPinned)
            {
                Update(_layout with { AccessPointPinned = accessPoint.IsPinned });
            }

            if (e.PropertyName == nameof(HostedModule.PresentationMode) && accessPoint.WindowState.Mode != _layout.AccessPointMode)
            {
                Update(_layout with { AccessPointMode = accessPoint.WindowState.Mode }); // r5.2: Simple / Advanced
            }
        };

        ResetLayoutCommand = new RelayCommand(() => ResetLayout());
        ToggleEditLayoutCommand = new RelayCommand(() => IsEditingLayout = !IsEditingLayout);
        EditLayoutCommand = new RelayCommand(() => IsEditingLayout = true); // r5.4.2: the Workspace bar's warning sign
        DrawToolCommand = new RelayCommand(() => Tool = Tool == LayoutTool.Draw ? LayoutTool.Resize : LayoutTool.Draw, () => IsEditingLayout);
        EraseToolCommand = new RelayCommand(() => Tool = Tool == LayoutTool.Erase ? LayoutTool.Resize : LayoutTool.Erase, () => IsEditingLayout);
        UndoLayoutCommand = new RelayCommand(UndoLayout, () => IsEditingLayout && _undo.Count > 0);
        DoneEditingCommand = new RelayCommand(() => IsEditingLayout = false, () => IsEditingLayout);
        var tiles = new List<ModuleTile> { new(accessPoint.Id, accessPoint.Title, () => Show(accessPoint.Id, null)) };
        if (ipModules)
        {
            IpTile = new ModuleTile(WorkspaceLayout.IpConfigurationModuleId, "IP Navigator", () => AddIpRequested?.Invoke(this, null)) { IsAvailable = true };
            tiles.Add(IpTile);
        }

        Palette = tiles;
        Place();
    }

    private readonly List<IWorkspaceModule> _ipModules = [];

    // 6.5-r3: modules hosted through the common path (registry types other than Access Point and IP Configuration).
    private readonly List<HostedModule> _hostedModules = [];
    private readonly Dictionary<HostedModule, (EventHandler<DockZone> Move, System.ComponentModel.PropertyChangedEventHandler Changed)> _hostedHandlers = [];

    /// <summary>6.5-r3: modules currently hosted through the common path.</summary>
    public IReadOnlyList<HostedModule> HostedModules => _hostedModules;

    /// <summary>
    /// 6.5-r3 — opens a module through the common hosting path: its placement (zone, window state) is the layout's
    /// <paramref name="entry"/>, marked open; Move to / Dock / Detach / hide / minimise / pin then work as for every other
    /// module, and its placement follows the topology (merge, reset, undo). Attaching sends nothing and activates nothing.
    /// </summary>
    /// <param name="module">Module instance (its <see cref="HostedModule.Id"/> is the entry's instance id).</param>
    /// <param name="entry">Saved or new placement.</param>
    /// <param name="save">Save the layout.</param>
    public void OpenHosted(HostedModule module, HostedModuleLayout entry, bool save)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.InstanceId != module.Id)
        {
            throw new ArgumentException($"Placement '{entry.InstanceId}' is not module '{module.Id}'.", nameof(entry));
        }

        if (!_hostedModules.Contains(module))
        {
            if (_hostedModules.Any(m => m.Id == module.Id))
            {
                throw new InvalidOperationException($"Another instance with id '{module.Id}' is already hosted.");
            }

            EventHandler<DockZone> move = (_, zone) => Move(module.Id, zone);
            System.ComponentModel.PropertyChangedEventHandler changed = (_, e) => OnHostedChanged(module, e.PropertyName);
            _hostedModules.Add(module);
            _hostedHandlers[module] = (move, changed);
            module.MoveRequested += move;
            module.PropertyChanged += changed;
            module.MetricsChanged += OnMetricsChanged;
        }

        var next = (_layout with { HostedModules = _layout.HostedModules.With(entry with { Open = true }) }).Clamped();
        if (save)
        {
            Update(next);
        }
        else
        {
            _layout = next;
        }

        Place();
    }

    /// <summary>
    /// 6.5-r3 — closes a module hosted through the common path: its view leaves the zones. <paramref name="forget"/>:
    /// its placement is removed (a closed instance that is never reopened, e.g. a Pulsator); otherwise it is kept, closed,
    /// for the next explicit opening (single modules such as the Probe Launcher).
    /// </summary>
    /// <param name="moduleId">Instance id.</param>
    /// <param name="forget">Remove the placement.</param>
    public void CloseHosted(string moduleId, bool forget)
    {
        ModuleWindowState? last = null;
        if (_hostedModules.FirstOrDefault(m => m.Id == moduleId) is { } module)
        {
            last = module.WindowState;
            var (move, changed) = _hostedHandlers[module];
            module.MoveRequested -= move;
            module.PropertyChanged -= changed;
            module.MetricsChanged -= OnMetricsChanged;
            _hostedHandlers.Remove(module);
            _hostedModules.Remove(module);
        }

        RemoveView(moduleId);
        if (_layout.HostedModules.Find(moduleId) is { } entry)
        {
            Update(_layout with
            {
                HostedModules = forget
                    ? _layout.HostedModules.Without(moduleId)
                    : _layout.HostedModules.With(entry with { Open = false, Window = (last ?? entry.Window).Reopened() }),
            });
        }

        Place();
    }

    /// <summary>6.5-r3: saved placement of a module of the common path (open or closed), or null.</summary>
    /// <param name="moduleId">Instance id.</param>
    public HostedModuleLayout? HostedPlacement(string moduleId) => _layout.HostedModules.Find(moduleId);

    /// <summary>
    /// 6.5-r3: saves a module window's position and pin (called by the window after a move or resize), for every module
    /// type: the placement is written to that module's own storage.
    /// </summary>
    /// <param name="module">Module.</param>
    public void SaveWindow(HostedModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        if (_layout.PlacementOf(module.Id) is { } placement)
        {
            Update(_layout.WithPlacement(placement with { Window = placement.Window with { Bounds = module.Bounds, Pinned = module.IsPinned } }));
        }
    }

    /// <summary>A hosted module's presentation or pin changed (user action): the layout follows it.</summary>
    private bool _applyingHosted;

    private void OnHostedChanged(HostedModule module, string? property)
    {
        if (_applyingHosted
            || property is not (HostedModule.PresentationProperty or nameof(HostedModule.IsPinned))
            || _layout.HostedModules.Find(module.Id) is not { Open: true } entry)
        {
            return;
        }

        var window = module.WindowState; // the module's bounds are its one desktop placement memory
        if (window != entry.Window)
        {
            Update(_layout with { HostedModules = _layout.HostedModules.With(entry with { Window = window }) });
            if (property == HostedModule.PresentationProperty)
            {
                Place();
            }
        }
    }

    /// <summary>The module with this id, among every module the workspace knows (Access Point, IP, hosted).</summary>
    private HostedModule? ModuleById(string moduleId) =>
        moduleId == AccessPoint.Id ? AccessPoint
        : _ipModules.FirstOrDefault(m => m.Id == moduleId) as HostedModule ?? _hostedModules.FirstOrDefault(m => m.Id == moduleId);

    /// <summary>Palette tile of Module 02 (null when not offered).</summary>
    public ModuleTile? IpTile { get; }

    /// <summary>The IP tile was clicked (null) or dropped in a zone: the application adds an instance.</summary>
    public event EventHandler<DockZone?>? AddIpRequested;

    /// <summary>An IP instance's Close was pressed: the application releases it (then calls <see cref="RemoveIp"/>).</summary>
    public event EventHandler<Guid>? IpCloseRequested;

    /// <summary>Adds an IP instance with its placement (saved when <paramref name="save"/>).</summary>
    /// <param name="module">Instance view model.</param>
    /// <param name="entry">Placement.</param>
    /// <param name="save">Save the layout.</param>
    public void AddIp(IWorkspaceModule module, IpInstanceLayout entry, bool save)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(entry);
        if (_ipModules.Any(m => m.Id == module.Id))
        {
            return;
        }

        _ipModules.Add(module);
        if (module is HostedModule hosted)
        {
            hosted.MetricsChanged += OnMetricsChanged;
        }
        module.MoveRequested += (_, zone) => Move(module.Id, zone);
        module.HideRequested += (_, _) => IpCloseRequested?.Invoke(this, entry.InstanceId);
        var next = (_layout with { IpInstances = _layout.IpInstances.With(entry) }).Clamped();
        if (save)
        {
            Update(next);
        }
        else
        {
            _layout = next;
        }

        Place();
    }

    /// <summary>Updates an IP instance's placement (zone, floating, bounds, pin, adapter, ping target) and saves it.</summary>
    /// <param name="instanceId">Instance.</param>
    /// <param name="change">New placement from the current one.</param>
    public void UpdateIp(Guid instanceId, Func<IpInstanceLayout, IpInstanceLayout> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (_layout.IpInstances.FirstOrDefault(i => i.InstanceId == instanceId) is not { } entry)
        {
            return;
        }

        Update(_layout with { IpInstances = _layout.IpInstances.With(change(entry)) });
        Place();
    }

    /// <summary>
    /// Phase 6.2.2 configuration restore / reset: replaces the whole layout (module options included). The application
    /// has released its IP instances first (<see cref="DetachIp"/>) and recreates the open ones afterwards.
    /// </summary>
    /// <param name="next">New layout.</param>
    public void ReplaceLayout(WorkspaceLayout next)
    {
        ArgumentNullException.ThrowIfNull(next);
        // 6.5-r3: modules still open through the common path keep a placement (never dropped by a replacement).
        foreach (var module in _hostedModules)
        {
            var entry = next.HostedModules.Find(module.Id);
            if (entry is not { Open: true })
            {
                next = next with
                {
                    HostedModules = next.HostedModules.With(entry is null
                        ? new HostedModuleLayout(module.TypeId, module.Id, module.Zone, true, module.WindowState)
                        : entry with { Open = true }),
                };
            }
        }

        next = next.Clamped();
        AccessPoint.IsMinimized = false;
        AccessPoint.Style = next.AccessPointStyle;
        AccessPoint.SoundEnabled = next.AccessPointSound;
        AccessPoint.RefreshSeconds = next.AccessPointRefreshSeconds;
        AccessPoint.SourceAdapterId = next.AccessPointAdapterId;
        AccessPoint.Bounds = next.AccessPointBounds;
        _undo.Clear();
        CancelTransient();
        Update(next); // options above rewrote the layout from the module: the replacement is applied last
        Place();
    }

    /// <summary>Removes an IP instance view from the zones without touching the saved layout (configuration restore).</summary>
    /// <param name="instanceId">Instance.</param>
    public void DetachIp(Guid instanceId)
    {
        RemoveView("ip:" + instanceId.ToString("N"));
    }

    private void RemoveView(string id)
    {
        _ipModules.RemoveAll(m => m.Id == id);
        foreach (var zone in Zones)
        {
            for (var i = zone.Modules.Count - 1; i >= 0; i--)
            {
                if (zone.Modules[i] is IWorkspaceModule m && m.Id == id)
                {
                    zone.Modules.RemoveAt(i);
                }
            }
        }
    }

    /// <summary>Saves the Access Point floating window position (called by the view after a move or resize).</summary>
    public void SaveAccessPointWindow() => Update(_layout with { AccessPointBounds = AccessPoint.Bounds, AccessPointPinned = AccessPoint.IsPinned });

    /// <summary>Access Point module open (docked or floating).</summary>
    public bool IsAccessPointOpen => _layout.AccessPointVisible;

    /// <summary>
    /// Opens the closed Access Point module: floating (desktop-only use, or it was floating) or docked in its last zone.
    /// Does nothing when it is already open.
    /// </summary>
    /// <param name="floating">Open in its own window.</param>
    /// <param name="recalled">Phase 6.3.2-a1: that window presents the Workspace-assigned module (opened from the collapsed shell).</param>
    public void OpenAccessPoint(bool floating, bool recalled = false)
    {
        if (_layout.AccessPointVisible)
        {
            return;
        }

        Update(_layout with
        {
            AccessPointVisible = true,
            AccessPointFloating = floating,
            AccessPointRecalled = floating && recalled,
            AccessPointHidden = false,
            AccessPointMinimized = false,
        });
        Place();
    }

    /// <summary>
    /// Remembered placement of a closed IP instance for this interface (taken: removed from the closed list), or null.
    /// </summary>
    /// <param name="adapterId">Interface GUID.</param>
    public IpInstanceLayout? TakeClosedIp(string? adapterId)
    {
        if (adapterId is null
            || _layout.ClosedIpInstances.FirstOrDefault(i => string.Equals(i.AdapterId, adapterId, StringComparison.OrdinalIgnoreCase)) is not { } entry)
        {
            return null;
        }

        Update(_layout with { ClosedIpInstances = _layout.ClosedIpInstances.Without(entry.InstanceId) });
        return entry;
    }

    /// <summary>Removes a released IP instance from the workspace; its placement is remembered for a later explicit opening.</summary>
    /// <param name="instanceId">Instance.</param>
    public void RemoveIp(Guid instanceId)
    {
        RemoveView("ip:" + instanceId.ToString("N"));

        var closed = _layout.ClosedIpInstances;
        if (_layout.IpInstances.FirstOrDefault(i => i.InstanceId == instanceId) is { AdapterId: not null } released)
        {
            closed = new IpInstanceList(closed
                .Where(i => !string.Equals(i.AdapterId, released.AdapterId, StringComparison.OrdinalIgnoreCase))
                .Append(released)
                .TakeLast(WorkspaceLayout.ClosedIpLimit));
        }

        Update(_layout with { IpInstances = _layout.IpInstances.Without(instanceId), ClosedIpInstances = closed });
        Place();
    }

    private IpInstanceLayout? EntryOf(string moduleId) =>
        _layout.IpInstances.FirstOrDefault(i => "ip:" + i.InstanceId.ToString("N") == moduleId);

    /// <summary>Placement or open state of a module changed (Launcher and window host refresh).</summary>
    public event EventHandler? ModulesChanged;

    /// <summary>The layout changed and must be saved.</summary>
    public event EventHandler<WorkspaceLayout>? LayoutChanged;

    public AccessPointModuleViewModel AccessPoint { get; }


    /// <summary>Module palette shown in the application bar.</summary>
    public IReadOnlyList<ModuleTile> Palette { get; }

    /// <summary>Phase 6.3: the zones of the current topology (reading order), with their docked modules.</summary>
    public ObservableCollection<WorkspaceZone> Zones { get; } = [];

    /// <summary>Phase 6.3: the separators of the current topology (handles shown in Edit layout).</summary>
    public ObservableCollection<SeparatorHandle> Separators { get; } = [];

    /// <summary>Modules of the former "left" zone (kept for existing callers; empty when that zone no longer exists).</summary>
    public ObservableCollection<object> LeftModules => ModulesIn(DockZone.Left);

    /// <summary>Modules of the former "right" zone (empty when that zone no longer exists).</summary>
    public ObservableCollection<object> RightModules => ModulesIn(DockZone.Right);

    /// <summary>Modules of the former "bottom" zone (empty when that zone no longer exists).</summary>
    public ObservableCollection<object> BottomModules => ModulesIn(DockZone.Bottom);

    /// <summary>Reset layout (Edit layout): default zones, every live module kept and reassigned; asks first.</summary>
    public RelayCommand ResetLayoutCommand { get; }

    /// <summary>Switches <see cref="IsEditingLayout"/>.</summary>
    public RelayCommand ToggleEditLayoutCommand { get; }

    /// <summary>r5.4.2: enters Edit layout (from the "some modules lack room" sign).</summary>
    public RelayCommand EditLayoutCommand { get; }

    /// <summary>Pencil tool on / off.</summary>
    public RelayCommand DrawToolCommand { get; }

    /// <summary>Eraser tool on / off.</summary>
    public RelayCommand EraseToolCommand { get; }

    /// <summary>Undo the last committed layout edit of this edit session.</summary>
    public RelayCommand UndoLayoutCommand { get; }

    /// <summary>Leave Edit layout.</summary>
    public RelayCommand DoneEditingCommand { get; }

    /// <summary>Asked before Reset layout (null: no question — tests, headless).</summary>
    public Func<string, bool>? Confirm { get; set; }

    /// <summary>
    /// Edit layout mode: zones stay visible even when empty, separators show handles, and the Draw / Remove / Undo /
    /// Reset / Done tools are offered. A session view state only — never saved; only committed edits are saved.
    /// Leaving the mode cancels a stroke or resize in progress and clears the undo history.
    /// </summary>
    public bool IsEditingLayout
    {
        get => _isEditingLayout;
        set
        {
            if (SetProperty(ref _isEditingLayout, value))
            {
                CancelTransient();
                _undo.Clear();
                Tool = LayoutTool.Resize;
                LayoutMessage = value ? EditHint : null;
                SyncGeometry(); // r5.1: the base layout is shown (and edited) while editing
                RaiseEditCommands();
                RaiseZones();
            }
        }
    }

    private const string EditHint = "Pencil: drag from an edge or separator to another to cut a zone. Drag a separator to resize it; eraser: click one to remove it.";

    private LayoutTool _tool;

    /// <summary>Current Edit layout tool.</summary>
    public LayoutTool Tool
    {
        get => _tool;
        set
        {
            if (SetProperty(ref _tool, value))
            {
                CancelDraw();
                OnPropertyChanged(nameof(IsDrawing));
                OnPropertyChanged(nameof(IsErasing));
                if (IsEditingLayout)
                {
                    LayoutMessage = value switch
                    {
                        LayoutTool.Draw => "Pencil: drag from the workspace edge or a separator to another; Esc cancels.",
                        LayoutTool.Erase => "Eraser: click a separator to remove it (zones merge, modules are kept).",
                        _ => EditHint,
                    };
                }
            }
        }
    }

    /// <summary>Pencil on (toolbar toggle).</summary>
    public bool IsDrawing
    {
        get => Tool == LayoutTool.Draw;
        set => Tool = value ? LayoutTool.Draw : Tool == LayoutTool.Draw ? LayoutTool.Resize : Tool;
    }

    /// <summary>Eraser on (toolbar toggle).</summary>
    public bool IsErasing
    {
        get => Tool == LayoutTool.Erase;
        set => Tool = value ? LayoutTool.Erase : Tool == LayoutTool.Erase ? LayoutTool.Resize : Tool;
    }

    private string? _layoutMessage;

    /// <summary>Edit layout guidance, or why the last stroke / removal was refused.</summary>
    public string? LayoutMessage { get => _layoutMessage; private set => SetProperty(ref _layoutMessage, value); }

    private DrawCandidate? _drawPreview;

    /// <summary>Stroke being drawn (cyan when valid, red with <see cref="LayoutMessage"/> when not), or null.</summary>
    public DrawCandidate? DrawPreview
    {
        get => _drawPreview;
        private set
        {
            if (SetProperty(ref _drawPreview, value))
            {
                OnPropertyChanged(nameof(HasDrawPreview));
            }
        }
    }

    public bool HasDrawPreview => _drawPreview is not null;

    /// <summary>Separators drawn / allowed, for the toolbar ("2 / 16 separators · 3 / 32 zones").</summary>
    public string CapacityText => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"{Topology.Separators.Count} / {DockTopology.MaxSeparators} separators · {Topology.Zones.Count} / {DockTopology.MaxZones} zones");

    public WorkspaceLayout Layout => _layout;

    /// <summary>Topology shown (Phase 6.3.1: a drag only moves a ghost; the topology changes at the release).</summary>
    public DockTopology Topology => _effective ?? _layout.Topology;

    /// <summary>True while a module is being dragged: empty zones are shown as drop targets.</summary>
    public bool IsPlacing
    {
        get => _isPlacing;
        set
        {
            if (SetProperty(ref _isPlacing, value))
            {
                RaiseZones();
            }
        }
    }

    /// <summary>
    /// Nothing docked (and not editing / placing): the view shows a hint instead of empty zones. Otherwise every zone
    /// of the topology is shown — an empty zone stays as an intentional empty area (no module is stretched into it).
    /// </summary>
    public bool IsEmpty => !IsEditingLayout && !IsPlacing && Zones.All(z => z.Modules.Count == 0);

    /// <summary>Zones are shown (not <see cref="IsEmpty"/>).</summary>
    public bool ZonesVisible => !IsEmpty;

    /// <summary>Moves a module to a zone (drag and drop, "Move to" menu). A hidden module is shown there.</summary>
    public void Move(string moduleId, DockZone zone)
    {
        if (moduleId == WorkspaceLayout.IpConfigurationModuleId)
        {
            AddIpRequested?.Invoke(this, zone); // palette tile dropped in a zone
            return;
        }

        if (EntryOf(moduleId) is { } entry)
        {
            if (entry.Zone != zone || entry.Floating || entry.Hidden)
            {
                UpdateIp(entry.InstanceId, e => e with { Zone = zone, Floating = false, Recalled = false, Hidden = false, Minimized = false });
            }

            return;
        }

        if (_hostedModules.FirstOrDefault(m => m.Id == moduleId) is { } hosted)
        {
            // 6.5-r3: the common path — docked in that zone (a window closes, a hidden module is shown there).
            if (hosted.CanDock && _layout.HostedModules.Find(moduleId) is { } placement && (placement.Zone != zone || !placement.IsDocked))
            {
                Update(_layout with
                {
                    HostedModules = _layout.HostedModules.With(placement with
                    {
                        Zone = zone, Open = true,
                        Window = placement.Window with { Floating = false, Recalled = false, Hidden = false, Minimized = false },
                    }),
                });
                Place();
            }

            return;
        }

        if (moduleId != AccessPoint.Id
            || (_layout.AccessPointZone == zone && _layout.AccessPointVisible && !_layout.AccessPointFloating && !_layout.AccessPointHidden))
        {
            return;
        }

        Update(_layout with
        {
            AccessPointZone = zone, AccessPointVisible = true, AccessPointFloating = false,
            AccessPointRecalled = false, AccessPointHidden = false, AccessPointMinimized = false,
        });
        Place();
    }

    /// <summary>Adds a hidden module from the palette, to <paramref name="zone"/> or to its last zone.</summary>
    public void Show(string moduleId, DockZone? zone)
    {
        if (moduleId == AccessPoint.Id)
        {
            Move(moduleId, zone ?? _layout.AccessPointZone);
        }
    }

    /// <summary>Removes a module from the workspace; its palette tile becomes available. Monitoring continues.</summary>
    public void Hide(string moduleId)
    {
        if (EntryOf(moduleId) is { } entry)
        {
            IpCloseRequested?.Invoke(this, entry.InstanceId);
            return;
        }

        if (moduleId != AccessPoint.Id || !_layout.AccessPointVisible)
        {
            return;
        }

        AccessPoint.IsMinimized = false; // reopened later as a normal window
        Update(_layout with { AccessPointVisible = false, AccessPointHidden = false, AccessPointMinimized = false });
        Place();
    }

    /// <summary>
    /// Phase 6.3 Reset layout: back to the default zones (two separators: left / right on top, bottom). Every live
    /// module stays open, docked modules keep their zone when it still exists or go to the default zone covering most of
    /// their former one; floating windows, drafts, monitoring and module options are untouched. Asks first
    /// (<see cref="Confirm"/>). Can be undone while editing.
    /// </summary>
    /// <returns>True when the layout was reset.</returns>
    public bool ResetLayout()
    {
        if (Confirm is { } confirm
            && !confirm("Reset the workspace zones to the default layout? Every open module is kept and moved to a default zone; nothing else changes."))
        {
            return false;
        }

        CancelTransient();
        Commit(DockTopology.Default.WithIdsFrom(null));
        LayoutMessage = IsEditingLayout ? "Default zones restored (Undo to go back)." : null;
        return true;
    }

    /// <summary>Docked modules of a zone (a new empty list when the zone does not exist).</summary>
    public ObservableCollection<object> ModulesIn(DockZone zone) => Zones.FirstOrDefault(z => z.Zone == zone)?.Modules ?? [];

    // ----- Phase 6.3: drawing, removing, resizing, undo ------------------------------------------------------

    private readonly Stack<DockTopology> _undo = new();

    /// <summary>Undo entries of this edit session (bounded by <see cref="DockTopology.UndoLimit"/>).</summary>
    public int UndoCount => _undo.Count;

    /// <summary>Preview of a stroke (shares and snapping tolerances); nothing is changed.</summary>
    public DrawCandidate? PreviewDraw(double x1, double y1, double x2, double y2, double toleranceX, double toleranceY)
    {
        if (!IsEditingLayout || Tool != LayoutTool.Draw)
        {
            return null;
        }

        var candidate = _layout.Topology.Draw(x1, y1, x2, y2, toleranceX, toleranceY, Limits(_layout.Topology));
        DrawPreview = candidate;
        LayoutMessage = candidate is null ? "Keep dragging to draw a separator." : candidate.Reason ?? "Release to add this separator.";
        return candidate;
    }

    /// <summary>Release of a stroke: adds the separator only when valid (otherwise nothing changes and the reason stays shown).</summary>
    /// <returns>True when a separator was added.</returns>
    public bool CommitDraw(double x1, double y1, double x2, double y2, double toleranceX, double toleranceY)
    {
        var candidate = PreviewDraw(x1, y1, x2, y2, toleranceX, toleranceY);
        DrawPreview = null;
        if (candidate?.Result is not { } next)
        {
            LayoutMessage = candidate?.Reason is { } reason ? "Not added: " + reason : "Nothing drawn.";
            return false;
        }

        Commit(next);
        LayoutMessage = "Separator added. Drag it to resize, or Undo.";
        return true;
    }

    /// <summary>Escape / tool change: drops the stroke in progress.</summary>
    public void CancelDraw()
    {
        if (DrawPreview is not null)
        {
            DrawPreview = null;
            LayoutMessage = IsEditingLayout ? "Stroke cancelled." : null;
        }
    }

    /// <summary>
    /// Keyboard / button alternative to drawing: cuts a zone in two through its middle, from one of its borders to the
    /// opposite one (same rules and limits as a drawn stroke).
    /// </summary>
    /// <param name="zone">Zone to split.</param>
    /// <param name="axis">Horizontal: top / bottom halves; vertical: left / right halves.</param>
    /// <returns>True when split.</returns>
    public bool SplitZone(DockZone zone, SeparatorAxis axis)
    {
        if (!IsEditingLayout || _layout.Topology.RectOf(zone) is not { } r)
        {
            return false;
        }

        const double tolerance = 0.001;
        var limits = Limits(_layout.Topology);
        var candidate = axis == SeparatorAxis.Horizontal
            ? _layout.Topology.Draw(r.X, r.CenterY, r.Right, r.CenterY, tolerance, tolerance, limits)
            : _layout.Topology.Draw(r.CenterX, r.Y, r.CenterX, r.Bottom, tolerance, tolerance, limits);
        if (candidate?.Result is not { } next)
        {
            LayoutMessage = "Cannot split this zone: " + (candidate?.Reason ?? "it is too small.");
            return false;
        }

        Commit(next);
        LayoutMessage = "Zone split. Drag the new separator to resize it, or Undo.";
        return true;
    }

    /// <summary>Removes a separator when the merge gives rectangles; otherwise says why (nothing changes).</summary>
    /// <returns>True when removed.</returns>
    public bool RemoveSeparator(int separatorId)
    {
        if (!IsEditingLayout)
        {
            return false;
        }

        if (_layout.Topology.Remove(separatorId, out var reason) is not { } next)
        {
            LayoutMessage = "Cannot remove this separator: " + reason;
            return false;
        }

        Commit(next);
        LayoutMessage = "Separator removed; the modules of the merged zones are kept, in order.";
        return true;
    }

    // ----- Phase 6.3.1: constrained resize with a ghost preview, magnetic merge, Auto Fit ----------------------

    private sealed record ResizeState(int Id, SeparatorAxis Axis, double Original, double Min, double Max, ZoneLimits Limits, DockTopology Baseline);

    private ResizeState? _resizing;
    private int? _mergeTargetId;

    private SeparatorGhost? _ghost;

    /// <summary>
    /// Drag preview of a separator (like GridSplitter.ShowsPreview): where it would go (clamped to its legal range), or
    /// where it would merge. Zones and widgets do not move until the release.
    /// </summary>
    public SeparatorGhost? Ghost
    {
        get => _ghost;
        private set
        {
            if (SetProperty(ref _ghost, value))
            {
                OnPropertyChanged(nameof(HasGhost));
            }
        }
    }

    public bool HasGhost => _ghost is not null;

    private MergeCandidate? _mergePreview;

    /// <summary>Merge offered at the release (dragged separator over a parallel one), or null.</summary>
    public MergeCandidate? MergePreview { get => _mergePreview; private set => SetProperty(ref _mergePreview, value); }

    /// <summary>
    /// Start of a separator drag: captures the baseline (geometry, ids, assignments) and the legal range once. Nothing
    /// changes and nothing is saved until <see cref="EndResize"/>. Resizing also works outside Edit layout.
    /// </summary>
    public void BeginResize(int separatorId)
    {
        var baseline = _layout.Topology;
        if (baseline.Separators.FirstOrDefault(s => s.Id == separatorId) is not { } separator)
        {
            return;
        }

        var limits = Limits(baseline);
        var range = baseline.LegalRange(separatorId, limits) ?? (separator.Position, separator.Position);
        _resizing = new ResizeState(separatorId, separator.Axis, separator.Position, range.Min, range.Max, limits, baseline);
        SyncGeometry(); // r5.1: a drag edits the base: the temporary adaptation is put aside meanwhile
        _mergeTargetId = null;
        _alignPartnerId = null;
        MergePreview = null;
        ShowGhost(separator.Position, blocked: false);
    }

    /// <summary>
    /// Pointer moved during a separator drag (<paramref name="position"/>: pointer coordinate across the separator,
    /// share). Clamps to the legal range (a blocked separator stays at its last legal position, flagged); offers a merge
    /// when the pointer is within ~12 DIPs of a facing parallel separator (released beyond ~20 DIPs). No rebuild, no save.
    /// </summary>
    public void PreviewResize(double position)
    {
        if (_resizing is not { } state || !double.IsFinite(position))
        {
            return;
        }

        var size = state.Axis == SeparatorAxis.Horizontal ? AreaHeight : AreaWidth;
        double enter = size > 0 ? MergeSnapDips / size : 0.02, leave = size > 0 ? MergeReleaseDips / size : 0.035;
        var target = MergeTargetNear(state, position, _mergeTargetId is null ? enter : leave);
        if (target != _mergeTargetId)
        {
            _mergeTargetId = target;
            MergePreview = target is { } id ? state.Baseline.Merge(state.Id, id, state.Limits) : null;
            MarkMerge(MergePreview);
            LayoutMessage = MergePreview switch
            {
                null => IsEditingLayout ? EditHint : null,
                { IsValid: true } m => "Release to merge: " + string.Join(", ", m.Eliminated.Select(z => state.Baseline.LabelOf(z)))
                                       + " joins " + string.Join(", ", m.Destination.Values.Distinct().Select(z => m.Result!.LabelOf(z))) + ".",
                { } m => "Cannot merge: " + m.Reason,
            };
        }

        if (MergePreview is { } merge && state.Baseline.Segments().FirstOrDefault(s => s.Separator.Id == merge.TargetId) is { } t)
        {
            _alignPartnerId = null; // the existing parallel merge keeps precedence (unchanged semantics)
            Ghost = new SeparatorGhost(state.Axis, t.Separator.Position, t.Start, t.End, Blocked: !merge.IsValid, Merge: true);
            return;
        }

        // Phase 6.3.2-a1: magnetic alignment with a collinear segment across a perpendicular separator (legal range only).
        double alignEnter = size > 0 ? AlignSnapDips / size : 0.01, alignLeave = size > 0 ? AlignReleaseDips / size : 0.02;
        if (AlignmentNear(state, position, _alignPartnerId is null ? alignEnter : alignLeave) is { } align
            && align.Position >= state.Min - 1e-6 && align.Position <= state.Max + 1e-6)
        {
            if (_alignPartnerId != (align.Junction.LowId == state.Id ? align.Junction.HighId : align.Junction.LowId))
            {
                _alignPartnerId = align.Junction.LowId == state.Id ? align.Junction.HighId : align.Junction.LowId;
                LayoutMessage = "Aligned with the segment across the junction. Release: align only. Shift + release: weld into one separator.";
            }

            ShowGhost(align.Position, blocked: false, align.Junction);
            return;
        }

        if (_alignPartnerId is not null)
        {
            _alignPartnerId = null;
            LayoutMessage = IsEditingLayout ? EditHint : null;
        }

        var clamped = Math.Clamp(position, state.Min, state.Max);
        ShowGhost(clamped, blocked: Math.Abs(clamped - position) > 1e-4);
    }

    /// <summary>
    /// Release (<paramref name="commit"/>) or Escape / lost capture (cancel). A release on a valid merge commits the
    /// merge (one structural edit); on a refused merge nothing changes; otherwise one geometry edit at the ghost
    /// position — zone ids and widget assignments are kept.
    /// </summary>
    /// <param name="commit">Release (true) or cancel.</param>
    /// <param name="weld">
    /// Phase 6.3.2-a1: Shift was held at the release. On a highlighted alignment the segments are aligned and welded in one
    /// undoable transaction (<see cref="DockTopology.Reorient"/>); anywhere else Shift changes nothing.
    /// </param>
    public void EndResize(bool commit, bool weld = false)
    {
        if (_resizing is not { } state)
        {
            return;
        }

        var ghost = Ghost;
        var merge = MergePreview;
        _resizing = null;
        _mergeTargetId = null;
        _alignPartnerId = null;
        MergePreview = null;
        MarkMerge(null);
        Ghost = null;
        if (!commit || state.Baseline != _layout.Topology)
        {
            SyncGeometry(); // r5.1: back to the adapted geometry over the unchanged base
            return; // cancelled, or the layout changed meanwhile: nothing is applied
        }

        if (merge is not null)
        {
            if (merge.Result is { } merged)
            {
                Commit(merged);
                LayoutMessage = "Separators merged; the widgets of the removed zone moved to the merged zone. Undo restores the zones.";
            }
            else
            {
                SyncGeometry();
            }

            return;
        }

        if (ghost is not { Merge: false } g)
        {
            SyncGeometry();
            return;
        }

        var moved = Math.Abs(g.Position - state.Original) > 1e-4 ? state.Baseline.Move(state.Id, g.Position, state.Limits) : state.Baseline;
        if (weld && g.Junction is { } junction)
        {
            // One transaction: align (geometry) then weld (structure); a refusal leaves only the alignment.
            var aligned = moved.Junctions().FirstOrDefault(j => j.ThroughId == junction.ThroughId && j.LowId == junction.LowId && j.HighId == junction.HighId && j.IsAligned);
            string? reason = null;
            if (aligned is not null && moved.Reorient(aligned, out reason) is { } welded)
            {
                Commit(welded);
                LayoutMessage = WeldedMessage(aligned);
                return;
            }

            LayoutMessage = "Not welded: " + (aligned is null ? "the segments could not be aligned exactly." : reason);
        }
        else if (g.Junction is not null)
        {
            LayoutMessage = "Segments aligned (still independent). Shift + release, or the junction's menu, welds them.";
        }

        if (moved != state.Baseline)
        {
            Commit(moved);
        }
        else
        {
            SyncGeometry(); // r5.1: nothing changed: the adapted geometry comes back
        }
    }

    // ----- Phase 6.3.2-a1: aligned junctions — weld / split -----------------------------------------------------

    /// <summary>Snap distance of a collinear alignment (DIPs) and its release distance.</summary>
    public const double AlignSnapDips = 8;

    public const double AlignReleaseDips = 14;

    private int? _alignPartnerId;

    private IReadOnlyList<DockJunction> _junctions = [];

    /// <summary>Exactly aligned junctions of the current zones (Edit layout markers: weld / split menu, keyboard).</summary>
    public IReadOnlyList<DockJunction> Junctions { get => _junctions; private set => SetProperty(ref _junctions, value); }

    /// <summary>
    /// Weld / split at an aligned junction (marker menu, keyboard): one structural, undoable edit; zones, their ids and
    /// widgets are unchanged. Refused with a reason (nothing changes) when not possible.
    /// </summary>
    /// <returns>True when the junction was reoriented.</returns>
    public bool ReorientJunction(DockJunction junction)
    {
        ArgumentNullException.ThrowIfNull(junction);
        CancelTransient();
        if (_layout.Topology.Reorient(junction, out var reason) is not { } next)
        {
            LayoutMessage = "Not changed: " + reason;
            return false;
        }

        Commit(next);
        LayoutMessage = WeldedMessage(junction);
        return true;
    }

    private IReadOnlyList<DockCrossing> _crossings = [];

    /// <summary>Phase 6.3.2-a1: plain crossings of the current zones (Edit layout markers: split either separator there).</summary>
    public IReadOnlyList<DockCrossing> Crossings { get => _crossings; private set => SetProperty(ref _crossings, value); }

    /// <summary>
    /// Splits one separator of a plain crossing into two independent segments (the other stays continuous): one
    /// structural, undoable edit; zones, ids and widgets unchanged. Refused with a reason (nothing changes) otherwise.
    /// </summary>
    /// <param name="crossing">A crossing of the current zones.</param>
    /// <param name="axis">Axis of the separator to split.</param>
    /// <returns>True when split.</returns>
    public bool SplitAtCrossing(DockCrossing crossing, SeparatorAxis axis)
    {
        ArgumentNullException.ThrowIfNull(crossing);
        CancelTransient();
        var (split, across) = axis == SeparatorAxis.Vertical ? (crossing.VerticalId, crossing.HorizontalId) : (crossing.HorizontalId, crossing.VerticalId);
        if (_layout.Topology.SplitAt(split, across, out var reason) is not { } next)
        {
            LayoutMessage = "Not split: " + reason;
            return false;
        }

        Commit(next);
        LayoutMessage = $"Split: the {(axis == SeparatorAxis.Vertical ? "vertical" : "horizontal")} separator is now two independent segments here. Zones and widgets are unchanged (Undo to go back).";
        return true;
    }

    private static string WeldedMessage(DockJunction junction)
    {
        var segments = junction.SegmentAxis == SeparatorAxis.Horizontal ? "horizontal" : "vertical";
        var other = junction.SegmentAxis == SeparatorAxis.Horizontal ? "vertical" : "horizontal";
        return $"Welded: the {segments} line is now one separator and the {other} one is split there. Zones and widgets are unchanged (Undo to go back).";
    }

    /// <summary>A collinear segment across a perpendicular separator the dragged one could align with, or null.</summary>
    private static (DockJunction Junction, double Position)? AlignmentNear(ResizeState state, double pointer, double snap)
    {
        var separators = state.Baseline.Separators;
        var source = separators.FirstOrDefault(s => s.Id == state.Id);
        if (source is null)
        {
            return null;
        }

        var candidates = new List<(DockJunction Junction, double Position)>();
        foreach (var other in separators.Where(o => o.Id != source.Id && o.Axis == source.Axis && Math.Abs(o.Position - pointer) <= snap))
        {
            if (source.End is { } through && other.Start == through)
            {
                candidates.Add((Junction(state.Baseline, through, source, other), other.Position));
            }

            if (source.Start is { } through2 && other.End == through2)
            {
                candidates.Add((Junction(state.Baseline, through2, other, source), other.Position));
            }
        }

        return candidates.Count == 0 ? null
            : candidates.OrderBy(c => Math.Abs(c.Position - pointer)).ThenBy(c => c.Junction.ThroughId).First();
    }

    private static DockJunction Junction(DockTopology topology, int throughId, DockSeparator low, DockSeparator high)
    {
        var through = topology.Separators.First(s => s.Id == throughId);
        var (x, y) = through.Axis == SeparatorAxis.Horizontal ? (high.Position, through.Position) : (through.Position, high.Position);
        return new DockJunction(throughId, low.Id, high.Id, low.Axis, x, y, IsAligned: true);
    }

    /// <summary>Keyboard resize of a focused separator: same solver, committed at once, undoable.</summary>
    public void NudgeSeparator(int separatorId, double delta)
    {
        var topology = _layout.Topology;
        if (_resizing is not null || topology.Separators.FirstOrDefault(s => s.Id == separatorId) is not { } separator)
        {
            return;
        }

        var next = topology.Move(separatorId, separator.Position + delta, Limits(topology));
        if (next != topology)
        {
            Commit(next);
        }
        else
        {
            LayoutMessage = "This separator cannot move further: a zone would be smaller than its widgets.";
        }
    }

    /// <summary>
    /// Phase 6.3.1 Auto Fit (double-click a separator, Enter on a focused one, or its menu): moves the separator to the
    /// natural edge of the content beside it — occupied low side: its widest / tallest preferred size; occupied high
    /// side: the same from the other edge. Both sides occupied: the candidate nearest to the current position (tie: the
    /// low side, i.e. left / top). Nothing happens when no candidate is legal or nothing would change. One undoable
    /// geometry edit; never merges, moves widgets or leaves the workspace.
    /// </summary>
    /// <returns>True when the separator moved.</returns>
    public bool AutoFitSeparator(int separatorId)
    {
        var topology = _layout.Topology;
        if (_resizing is not null || topology.Separators.FirstOrDefault(s => s.Id == separatorId) is not { } separator
            || AreaWidth <= 0 || AreaHeight <= 0)
        {
            return false;
        }

        var horizontal = separator.Axis == SeparatorAxis.Horizontal;
        var (low, high) = topology.ZonesBeside(separatorId);
        double? Preferred(DockZoneArea zone) => PreferredShare(zone.Zone, horizontal);

        var candidates = new List<double>();
        var lowFits = low.Select(z => Preferred(z) is { } p ? (horizontal ? z.Rect.Y : z.Rect.X) + p : (double?)null).OfType<double>().ToList();
        var highFits = high.Select(z => Preferred(z) is { } p ? (horizontal ? z.Rect.Bottom : z.Rect.Right) - p : (double?)null).OfType<double>().ToList();
        if (lowFits.Count > 0)
        {
            candidates.Add(lowFits.Max());
        }

        if (highFits.Count > 0)
        {
            candidates.Add(highFits.Min());
        }

        var limits = Limits(topology);
        var range = topology.LegalRange(separatorId, limits);
        foreach (var candidate in candidates
                     .Select((value, order) => (Value: value, Order: order))
                     .OrderBy(c => Math.Abs(c.Value - separator.Position)).ThenBy(c => c.Order)
                     .Select(c => c.Value))
        {
            if (range is { } r && candidate >= r.Min - 1e-6 && candidate <= r.Max + 1e-6 && Math.Abs(candidate - separator.Position) > 1 / Math.Max(AreaWidth, AreaHeight))
            {
                var next = topology.Move(separatorId, candidate, limits);
                if (next != topology)
                {
                    Commit(next);
                    LayoutMessage = "Separator fitted to the content.";
                    return true;
                }
            }
        }

        LayoutMessage = candidates.Count == 0 ? "Auto fit: no widget beside this separator." : "Auto fit: no better legal position.";
        return false;
    }

    private void ShowGhost(double position, bool blocked, DockJunction? junction = null)
    {
        if (_resizing is not { } state || state.Baseline.Segments().FirstOrDefault(s => s.Separator.Id == state.Id) is not { } segment)
        {
            Ghost = null;
            return;
        }

        Ghost = new SeparatorGhost(state.Axis, Math.Round(position, 4), segment.Start, segment.End, blocked, Merge: false) { Junction = junction };
    }

    /// <summary>A parallel separator facing the dragged one, within <paramref name="snap"/> of the pointer, or null.</summary>
    private static int? MergeTargetNear(ResizeState state, double pointer, double snap)
    {
        var segments = state.Baseline.Segments();
        if (segments.FirstOrDefault(s => s.Separator.Id == state.Id) is not { } source)
        {
            return null;
        }

        return segments
            .Where(s => s.Separator.Id != state.Id && s.Separator.Axis == state.Axis
                        && Math.Min(s.End, source.End) - Math.Max(s.Start, source.Start) > 2 * DockTopology.MinimumZoneShare
                        && Math.Abs(s.Separator.Position - pointer) <= snap)
            .OrderBy(s => Math.Abs(s.Separator.Position - pointer)).ThenBy(s => s.Separator.Id)
            .Select(s => (int?)s.Separator.Id)
            .FirstOrDefault();
    }

    private void MarkMerge(MergeCandidate? merge)
    {
        foreach (var zone in Zones)
        {
            zone.IsMergeVictim = merge is { IsValid: true } m && m.Eliminated.Contains(zone.Zone);
            zone.IsTarget = merge is { IsValid: true } d && d.Destination.Values.Contains(zone.Zone);
        }
    }

    // ----- Phase 6.3.1: content-aware limits ------------------------------------------------------------------

    /// <summary>Hit area / merge distances, in DIPs (approved starting values).</summary>
    public const double MergeSnapDips = 12;

    public const double MergeReleaseDips = 20;

    /// <summary>Zone chrome around the stacked widgets (margin, border, padding), DIPs.</summary>
    public const double ZoneChromeWidth = 22;

    public const double ZoneChromeHeight = 22;

    /// <summary>Space between stacked widgets, DIPs.</summary>
    public const double StackSpacing = 8;

    /// <summary>Structural minimum of an empty zone, DIPs.</summary>
    public const double EmptyZoneDips = 48;

    private double _areaWidth;
    private double _areaHeight;

    /// <summary>Usable size of the zones area (DIPs), reported by the view; 0 while unknown.</summary>
    public double AreaWidth => _areaWidth;

    public double AreaHeight => _areaHeight;

    /// <summary>The view reports the zones area size (DIPs) after a layout change.</summary>
    public void SetAreaSize(double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 0 || height < 0
            || (Math.Abs(width - _areaWidth) < 0.5 && Math.Abs(height - _areaHeight) < 0.5))
        {
            return;
        }

        _areaWidth = width;
        _areaHeight = height;
        OnPropertyChanged(nameof(AreaWidth));
        OnPropertyChanged(nameof(AreaHeight));
        OnPropertyChanged(nameof(IsOverflowing));
        OnPropertyChanged(nameof(HasConstrainedZones));
        SyncGeometry(); // r5.1: the adaptation depends on the viewport size
    }

    /// <summary>Widgets docked in a zone, in stack order (from the layout, not from the view).</summary>
    private IEnumerable<HostedModule> DockedIn(DockZone zone)
    {
        // 6.5-r3: every module type through the common placement form, in stack order.
        foreach (var placement in _layout.Placements.Where(p => p.IsDocked && p.Zone == zone))
        {
            if (ModuleById(placement.InstanceId) is { } module)
            {
                yield return module;
            }
        }
    }

    /// <summary>Content minimum of a zone in DIPs: widest minimum width; stacked minimum heights. Empty: structural.</summary>
    public (double Width, double Height) ZoneMinimumDips(DockZone zone)
    {
        var widgets = DockedIn(zone).Select(m => m.Metrics).ToList();
        if (widgets.Count == 0)
        {
            return (EmptyZoneDips, EmptyZoneDips);
        }

        // r5.1 (BUG-03 / BUG-06): the useful minimum is what one widget needs in its current state (measured content at
        // its minimum width, with its own chrome) plus the zone chrome: stacked widgets scroll inside their zone, so
        // their sum is a wish (see ZoneWantedHeightDips), never a hard minimum that blocks separators or grows the area.
        return (widgets.Max(w => w.MinWidth) + ZoneChromeWidth,
            widgets.Max(w => w.MinHeight) + StackSpacing + ZoneChromeHeight);
    }

    /// <summary>
    /// r5.1: height a zone would like in order to show every docked widget completely, stacked (DIPs); the local
    /// adaptation borrows up to this from an adjacent empty zone. Empty zone: its structural minimum.
    /// </summary>
    public double ZoneWantedHeightDips(DockZone zone)
    {
        var widgets = DockedIn(zone).Select(m => m.Metrics).ToList();
        return widgets.Count == 0
            ? EmptyZoneDips
            : widgets.Sum(w => w.MinHeight) + (StackSpacing * widgets.Count) + ZoneChromeHeight;
    }

    // ----- r5.1: local adaptive geometry (BUG-06) ---------------------------------------------------------------
    //
    // The saved layout (_layout.Topology) is the user's base. The topology shown may differ temporarily: when a zone's
    // widgets need more height than the zone has (AP Details opened), the zone borrows height from a directly adjacent
    // EMPTY zone by moving the one separator between them — only when that separator borders exactly these two zones,
    // is not welded, and every other zone rectangle and separator segment stays exactly the same. The borrowed space is
    // given back as soon as it is no longer needed (base unchanged, nothing saved). No donor: geometry unchanged, the
    // zone scrolls locally. Suspended while the layout is being edited or a separator dragged (edits apply to the base).

    private DockTopology? _effective;

    /// <summary>r5.1: the temporary adapted topology shown instead of the base, or null when none.</summary>
    public DockTopology? AdaptedTopology => _effective;

    private DockTopology? ComputeAdaptation()
    {
        var baseTopology = _layout.Topology;
        if (AreaWidth <= 0 || AreaHeight <= 0 || IsEditingLayout || _resizing is not null)
        {
            return null;
        }

        var current = baseTopology;
        var used = new HashSet<DockZone>();
        foreach (var area in baseTopology.Zones)
        {
            if (used.Contains(area.Zone) || !DockedIn(area.Zone).Any())
            {
                continue;
            }

            var rect = current.RectOf(area.Zone)!.Value;
            var missing = (ZoneWantedHeightDips(area.Zone) - (rect.Height * AreaHeight)) / AreaHeight;
            if (missing <= 0.5 / AreaHeight)
            {
                continue;
            }

            if (Borrow(current, area.Zone, missing, SeparatorAxis.Horizontal) is { } borrowed)
            {
                current = borrowed.Topology;
                used.Add(area.Zone);
                used.Add(borrowed.Donor);
            }
        }

        // r5.4 (bounded Workspace): the same local rule across: a zone narrower than its widest module borrows width from a
        // directly adjacent empty zone of the same row (never another zone, never the outer bounds).
        var usedAcross = new HashSet<DockZone>();
        foreach (var area in baseTopology.Zones)
        {
            if (usedAcross.Contains(area.Zone) || !DockedIn(area.Zone).Any())
            {
                continue;
            }

            var rect = current.RectOf(area.Zone)!.Value;
            var missing = (ZoneMinimumDips(area.Zone).Width - (rect.Width * AreaWidth)) / AreaWidth;
            if (missing <= 0.5 / AreaWidth)
            {
                continue;
            }

            if (Borrow(current, area.Zone, missing, SeparatorAxis.Vertical) is { } borrowed)
            {
                current = borrowed.Topology;
                usedAcross.Add(area.Zone);
                usedAcross.Add(borrowed.Donor);
            }
        }

        return current == baseTopology ? null : current;
    }

    /// <summary>
    /// Moves one separator so that <paramref name="zone"/> grows into a directly adjacent empty zone: a horizontal
    /// separator (height, same column) or, r5.4, a vertical one (width, same row).
    /// </summary>
    private (DockTopology Topology, DockZone Donor)? Borrow(DockTopology topology, DockZone zone, double missing, SeparatorAxis axis)
    {
        var rect = topology.RectOf(zone)!.Value;
        var across = axis == SeparatorAxis.Vertical;
        var welded = topology.Junctions().Where(j => j.IsAligned).SelectMany(j => new[] { j.ThroughId, j.LowId, j.HighId }).ToHashSet();
        foreach (var separator in topology.Separators.Where(s => s.Axis == axis && !welded.Contains(s.Id)))
        {
            var (low, high) = topology.ZonesBeside(separator.Id);
            if (low.Count != 1 || high.Count != 1)
            {
                continue; // the separator borders other zones too: moving it would change them
            }

            var below = low[0].Zone == zone;
            if (!below && high[0].Zone != zone)
            {
                continue;
            }

            var donor = below ? high[0] : low[0];
            var aligned = across
                ? Math.Abs(donor.Rect.Y - rect.Y) <= 1e-6 && Math.Abs(donor.Rect.Height - rect.Height) <= 1e-6
                : Math.Abs(donor.Rect.X - rect.X) <= 1e-6 && Math.Abs(donor.Rect.Width - rect.Width) <= 1e-6;
            if (DockedIn(donor.Zone).Any() || !aligned)
            {
                continue; // occupied, or not the same column / row: not a local boundary
            }

            var spare = across ? donor.Rect.Width - (EmptyZoneDips / AreaWidth) : donor.Rect.Height - (EmptyZoneDips / AreaHeight);
            var delta = Math.Min(missing, spare);
            if (delta <= 1e-4)
            {
                continue;
            }

            var target = separator.Position + (below ? delta : -delta);
            var moved = topology.Move(separator.Id, target);
            if (moved == topology || !OnlyChanged(topology, moved, zone, donor.Zone, separator.Id))
            {
                continue;
            }

            return (moved, donor.Zone);
        }

        return null;
    }

    /// <summary>Every zone rectangle and separator segment other than the two zones and the moved separator is identical.</summary>
    private static bool OnlyChanged(DockTopology before, DockTopology after, DockZone a, DockZone b, int separatorId)
    {
        if (before.Zones.Count != after.Zones.Count)
        {
            return false;
        }

        foreach (var zone in before.Zones.Where(z => z.Zone != a && z.Zone != b))
        {
            if (after.RectOf(zone.Zone) is not { } r || !Same(r, zone.Rect))
            {
                return false;
            }
        }

        var afterSegments = after.Segments().ToDictionary(x => x.Separator.Id);
        return before.Segments().Where(x => x.Separator.Id != separatorId).All(x =>
            afterSegments.TryGetValue(x.Separator.Id, out var y)
            && Math.Abs(x.Start - y.Start) < 1e-6 && Math.Abs(x.End - y.End) < 1e-6 && Math.Abs(x.Separator.Position - y.Separator.Position) < 1e-6);

        static bool Same(ZoneRect x, ZoneRect y) =>
            Math.Abs(x.X - y.X) < 1e-6 && Math.Abs(x.Y - y.Y) < 1e-6 && Math.Abs(x.Width - y.Width) < 1e-6 && Math.Abs(x.Height - y.Height) < 1e-6;
    }

    /// <summary>Preferred size of a zone across a separator (share), or null for an empty zone or unknown area.</summary>
    private double? PreferredShare(DockZone zone, bool height)
    {
        var widgets = DockedIn(zone).Select(m => m.Metrics).ToList();
        if (widgets.Count == 0 || AreaWidth <= 0 || AreaHeight <= 0)
        {
            return null;
        }

        return height
            ? (widgets.Sum(w => w.PreferredHeight) + (StackSpacing * widgets.Count) + ZoneChromeHeight) / AreaHeight
            : (widgets.Max(w => w.PreferredWidth) + ZoneChromeWidth) / AreaWidth;
    }

    /// <summary>
    /// Zone limits (shares) for an operation on <paramref name="baseline"/>: content minimums of occupied zones, the
    /// structural minimum elsewhere, relaxed to the baseline sizes (an already tight layout stays legal and can only be
    /// relieved). Unknown area size: structural shares only.
    /// </summary>
    public ZoneLimits Limits(DockTopology baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        if (AreaWidth <= 0 || AreaHeight <= 0)
        {
            return ZoneLimits.Structural.RelaxedTo(baseline);
        }

        var minimums = baseline.Zones.ToDictionary(z => z.Zone, z =>
        {
            var (w, h) = ZoneMinimumDips(z.Zone);
            return (w / AreaWidth, h / AreaHeight);
        });
        return new ZoneLimits(minimums, EmptyZoneDips / AreaWidth, EmptyZoneDips / AreaHeight).RelaxedTo(baseline);
    }

    /// <summary>
    /// Smallest area (DIPs) in which every zone fits its content at the current shares; the view uses it as the
    /// minimum size of the zones area, so a small window scrolls the whole workspace instead of squeezing widgets.
    /// </summary>
    public (double Width, double Height) RequiredAreaSize
    {
        get
        {
            double width = 0, height = 0;
            foreach (var zone in _layout.Topology.Zones)
            {
                var (w, h) = ZoneMinimumDips(zone.Zone);
                width = Math.Max(width, w / Math.Max(zone.Rect.Width, 0.01));
                height = Math.Max(height, h / Math.Max(zone.Rect.Height, 0.01));
            }

            return (Math.Min(width, 8000), Math.Min(height, 6000));
        }
    }

    /// <summary>
    /// The window is smaller than <see cref="RequiredAreaSize"/>. r5.4 (bounded Workspace): this never enlarges the
    /// canvas any more — the modules concerned scroll inside their zone; the view says so.
    /// </summary>
    public bool IsOverflowing => AreaWidth > 0 && (RequiredAreaSize.Width > AreaWidth + 1 || RequiredAreaSize.Height > AreaHeight + 1);

    /// <summary>r5.4.2: the Workspace bar shows its warning sign (after local adaptation, some zone still lacks room).</summary>
    public bool HasConstrainedZones => ConstrainedZones.Count > 0;

    /// <summary>r5.4: zones (as shown) narrower or lower than their content minimum: those modules scroll inside the zone.</summary>
    public IReadOnlyList<DockZone> ConstrainedZones => AreaWidth <= 0 || AreaHeight <= 0
        ? []
        : Topology.Zones.Where(z =>
        {
            var (w, h) = ZoneMinimumDips(z.Zone);
            return DockedIn(z.Zone).Any() && ((z.Rect.Width * AreaWidth) + 1 < w || (z.Rect.Height * AreaHeight) + 1 < h);
        }).Select(z => z.Zone).ToList();

    private void OnMetricsChanged(object? sender, EventArgs e)
    {
        SyncGeometry(); // r5.1: content grew or shrank: borrow or give back space locally
        OnPropertyChanged(nameof(RequiredAreaSize));
        OnPropertyChanged(nameof(IsOverflowing));
        OnPropertyChanged(nameof(HasConstrainedZones));
    }

    /// <summary>
    /// Undo the last layout edit of this edit session: only the zones change back. Module placements made since (moves,
    /// opens, closes) are not reverted: docked modules whose zone no longer exists go to the zone covering most of it.
    /// Never reopens a closed module, never touches network settings.
    /// </summary>
    public void UndoLayout()
    {
        if (_undo.Count == 0)
        {
            return;
        }

        CancelTransient();
        var previous = _undo.Pop();
        Apply(previous);
        LayoutMessage = "Last layout edit undone.";
    }

    private void Commit(DockTopology next)
    {
        if (next == _layout.Topology)
        {
            return;
        }

        _undo.Push(_layout.Topology);
        if (_undo.Count > DockTopology.UndoLimit)
        {
            var keep = _undo.Take(DockTopology.UndoLimit).Reverse().ToList();
            _undo.Clear();
            foreach (var t in keep)
            {
                _undo.Push(t);
            }
        }

        Apply(next);
    }

    private void Apply(DockTopology next)
    {
        Update(_layout.WithTopology(next));
        Place();
        RaiseEditCommands();
    }

    private void CancelTransient()
    {
        DrawPreview = null;
        if (_resizing is not null)
        {
            _resizing = null;
            _mergeTargetId = null;
            _alignPartnerId = null;
            MergePreview = null;
            MarkMerge(null);
            Ghost = null;
        }
    }

    private void RaiseEditCommands()
    {
        DrawToolCommand.RaiseCanExecuteChanged();
        EraseToolCommand.RaiseCanExecuteChanged();
        UndoLayoutCommand.RaiseCanExecuteChanged();
        DoneEditingCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(UndoCount));
        OnPropertyChanged(nameof(CapacityText));
    }

    /// <summary>Phase 6.3: zone under a point (shares) of the shown topology, or null — drop and dock targets.</summary>
    public DockZone? ZoneAt(double x, double y) => Topology.ZoneAt(x, y);

    /// <summary>Highlights the target zone of a drag in progress (null clears).</summary>
    public void HighlightZone(DockZone? zone)
    {
        foreach (var z in Zones)
        {
            z.IsTarget = zone is { } target && z.Zone == target;
        }
    }

    /// <summary>
    /// Keeps <see cref="Zones"/> and <see cref="Separators"/> in step with the shown topology: zone objects (and their
    /// module lists) are reused by id, rectangles and labels updated, removed zones dropped (their modules have already
    /// been reassigned by <see cref="WorkspaceLayout.WithTopology"/>).
    /// </summary>
    private void SyncGeometry()
    {
        _effective = ComputeAdaptation(); // r5.1: temporary local adaptation over the saved base (never saved)
        var topology = Topology;
        for (var i = Zones.Count - 1; i >= 0; i--)
        {
            if (!topology.Contains(Zones[i].Zone))
            {
                Zones[i].Modules.Clear();
                Zones.RemoveAt(i);
            }
        }

        for (var index = 0; index < topology.Zones.Count; index++)
        {
            var area = topology.Zones[index];
            // Phase 6.3.1: zone objects (and their module hosts) are reused by id and never reordered: the view places
            // them by shares, so moving a separator only updates rectangles — no container is rebuilt or re-parented.
            var zone = Zones.FirstOrDefault(z => z.Zone == area.Zone);
            if (zone is null)
            {
                zone = new WorkspaceZone(area.Zone);
                Zones.Add(zone);
            }

            zone.Rect = area.Rect;
            zone.Label = topology.LabelOf(area.Zone);
            var docked = DockedIn(area.Zone).Select(m => m.Metrics).ToList();
            zone.ContentMinWidth = docked.Count == 0 ? 0 : docked.Max(w => w.MinWidth);
        }

        var segments = topology.Segments();
        for (var i = Separators.Count - 1; i >= 0; i--)
        {
            if (segments.All(s => s.Separator.Id != Separators[i].Id))
            {
                Separators.RemoveAt(i);
            }
        }

        foreach (var segment in segments)
        {
            if (Separators.FirstOrDefault(h => h.Id == segment.Separator.Id) is { } handle)
            {
                if (handle.Segment != segment)
                {
                    handle.Segment = segment;
                }
            }
            else
            {
                Separators.Add(new SeparatorHandle(segment));
            }
        }

        var junctions = topology.Junctions().Where(j => j.IsAligned).ToList();
        if (!junctions.SequenceEqual(Junctions))
        {
            Junctions = junctions;
        }

        var crossings = topology.Crossings();
        if (!crossings.SequenceEqual(Crossings))
        {
            Crossings = crossings;
        }

        OnPropertyChanged(nameof(Topology));
        OnPropertyChanged(nameof(CapacityText));
        OnPropertyChanged(nameof(RequiredAreaSize));
        OnPropertyChanged(nameof(IsOverflowing));
        OnPropertyChanged(nameof(HasConstrainedZones));
    }

    private void Update(WorkspaceLayout next)
    {
        next = next.Clamped(); // Phase 6.3: every module in a zone that exists
        if (next == _layout)
        {
            return;
        }

        _layout = next;
        OnPropertyChanged(nameof(Layout));
        LayoutChanged?.Invoke(this, next);
    }

    /// <summary>Puts the Access Point module and the docked IP instances in their zones (each at most once).</summary>
    private void Place()
    {
        SyncGeometry();
        var wanted = new Dictionary<DockZone, List<IWorkspaceModule>>();
        foreach (var zone in Zones)
        {
            wanted[zone.Zone] = [];
        }

        // 6.5-r3: one loop for every module type (Access Point, IP instances, hosted modules), in stack order. A hidden
        // module keeps its zone logically, without a placeholder; a placement whose module is not open here is skipped.
        foreach (var placement in _layout.Placements)
        {
            if (ModuleById(placement.InstanceId) is not { } module || !placement.Open)
            {
                continue;
            }

            if (module != AccessPoint)
            {
                module.Zone = placement.Zone;
            }

            if (placement.IsDocked && wanted.TryGetValue(placement.Zone, out var list))
            {
                list.Add(module);
            }
        }

        foreach (var zone in Zones)
        {
            var modules = zone.Modules;
            var target = wanted[zone.Zone];
            for (var i = modules.Count - 1; i >= 0; i--)
            {
                if (!target.Contains(modules[i]))
                {
                    modules.RemoveAt(i);
                }
            }

            for (var position = 0; position < target.Count; position++)
            {
                var index = modules.IndexOf(target[position]);
                if (index < 0)
                {
                    modules.Insert(position, target[position]);
                }
                else if (index != position)
                {
                    modules.Move(index, position);
                }
            }
        }

        AccessPoint.Zone = _layout.AccessPointZone;
        if (_layout.AccessPointVisible)
        {
            AccessPoint.LoadPresentation(_layout.AccessPointFloating, _layout.AccessPointRecalled, _layout.AccessPointHidden, _layout.AccessPointMinimized);
        }

        AccessPoint.IsPinned = _layout.AccessPointPinned;
        SetChoices(AccessPoint, AccessPoint.Zone, !AccessPoint.IsDockedPresentation);
        foreach (var entry in _layout.IpInstances)
        {
            if (_ipModules.FirstOrDefault(m => m.Id == "ip:" + entry.InstanceId.ToString("N")) is HostedModule module)
            {
                SetChoices(module, entry.Zone, entry.Floating || entry.Hidden);
            }
        }

        // 6.5-r3: hosted modules follow their placement (the layout is their presentation memory, as for the Access Point).
        _applyingHosted = true;
        try
        {
            foreach (var module in _hostedModules.ToList())
            {
                if (_layout.HostedModules.Find(module.Id) is { Open: true } placement)
                {
                    var w = placement.Window;
                    module.IsPinned = w.Pinned;
                    module.LoadPresentation(w.Floating, w.Recalled, w.Hidden, w.Minimized);
                    SetChoices(module, placement.Zone, !placement.IsDocked);
                }
            }
        }
        finally
        {
            _applyingHosted = false;
        }

        Palette[0].IsAvailable = !_layout.AccessPointVisible;
        OnPropertyChanged(nameof(IsAccessPointOpen));
        ModulesChanged?.Invoke(this, EventArgs.Empty);
        RaiseZones();
    }

    /// <summary>"Move to" entries of a module for the current zones (the current zone checked when docked).</summary>
    private void SetChoices(HostedModule module, DockZone current, bool floating)
    {
        var topology = _layout.Topology;
        var choices = topology.Zones
            .Select(z => new ZoneChoice(z.Zone, topology.LabelOf(z.Zone), !floating && z.Zone == current, () => module.MoveTo(z.Zone)))
            .ToList();
        if (module.ZoneChoices.Count != choices.Count
            || module.ZoneChoices.Zip(choices).Any(p => p.First.Zone != p.Second.Zone || p.First.Label != p.Second.Label || p.First.IsCurrent != p.Second.IsCurrent))
        {
            module.ZoneChoices = choices;
        }
    }

    private void RaiseZones()
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ZonesVisible));
    }
}
