using EvaPulse.Presentation.IpConfig;

namespace EvaPulse.Presentation.Workspace;

/// <summary>Where a module is, as shown by the Launcher (text and tooltip carry it, colour is never the only cue).</summary>
public enum ModulePlacement
{
    /// <summary>In a Workspace zone.</summary>
    Docked,

    /// <summary>In its own window, shown.</summary>
    Visible,

    /// <summary>In its own window, minimised (still running).</summary>
    Minimized,

    /// <summary>Not open (its settings and last placement are kept for the next explicit opening).</summary>
    Closed,

    /// <summary>Phase 6.3.2 compact mode: open (running, draft kept) but its compact window is hidden.</summary>
    Hidden,
}

/// <summary>
/// Phase 6.3.1: layout metrics of a widget, in DIPs, independent of the width it is currently stretched to. The Dynamic
/// Workspace derives zone minimums (largest minimum width; stacked minimum heights) and Auto Fit targets (preferred
/// sizes) from them. Widths are declared by the module type; heights are measured by the view at those widths when the
/// content changes (expand / collapse, notices), never continuously from the stretched size.
/// </summary>
/// <param name="MinWidth">Narrowest usable width (header, selector, editor rows stay usable).</param>
/// <param name="MinHeight">Height of the content at <paramref name="MinWidth"/>.</param>
/// <param name="PreferredWidth">Natural width.</param>
/// <param name="PreferredHeight">Height of the content at <paramref name="PreferredWidth"/>.</param>
public sealed record WidgetMetrics(double MinWidth, double MinHeight, double PreferredWidth, double PreferredHeight);

/// <summary>
/// r5.1 (BUG-05 / UX-02) — how a module's own window may be resized, per axis. Fit-content height: the window height
/// always follows the content (a manual resize snaps back; expanding / collapsing details re-fits it), within the work
/// area (the content scrolls when taller). Stretch height: the content uses extra height (a chart). Width: the user's,
/// up to <see cref="MaxContentWidth"/> when the content has a useful maximum.
/// </summary>
/// <param name="StretchHeight">The content fills extra height usefully.</param>
/// <param name="MaxContentWidth">Widest useful content (DIPs), or null for no maximum.</param>
/// <param name="OpenAtPreferredSize">6.5-m3.2: a stretch module without saved bounds opens (or switches to this mode)
/// at its preferred size instead of its natural content height (Advanced Pulsator: the chart gets the room). Saved
/// sizes still win.</param>
public sealed record ModuleSizing(bool StretchHeight = false, double? MaxContentWidth = null, double? MinWindowWidth = null,
    bool OpenAtPreferredSize = false)
{
    /// <summary>Fit-content height, free width.</summary>
    public static ModuleSizing Default { get; } = new();
}

/// <summary>
/// Phase 6.2.2 — common lifecycle of an instrument (Access Point, IP Configuration, later modules): one view model
/// and one live instance per logical module whatever its placement. Docked ⇄ floating ⇄ minimised never recreate it;
/// only Close releases it. The standard header binds to these commands in this order:
/// Settings, Dock / Detach, Minimize, Pin, Close.
/// </summary>
public abstract class HostedModule : ObservableObject, IWorkspaceModule
{
    // Phase 6.3.2-a1 — one presentation per widget, independent of the shell mode:
    //   docked     (!_isFloating, !_isHidden): in its Workspace zone (seen while the shell is expanded);
    //   window     (_isFloating, !_isHidden): its own desktop window, shown or minimised;
    //   hidden     (_isHidden): open and running, presented nowhere.
    // _isRecalled marks a window that presents a Workspace-assigned widget (recalled from the collapsed shell);
    // a window without it is a genuinely detached widget. Zone (Workspace destination) and Bounds (desktop placement)
    // are two separate memories; the shell mode never changes any of these by itself.
    private bool _isFloating;
    private bool _isRecalled;
    private bool _isHidden;
    private bool _isMinimized;
    private bool _isPinned;
    private bool _isCompactMode;

    protected HostedModule()
    {
        SettingsCommand = new RelayCommand(() => SettingsRequested?.Invoke(this, EventArgs.Empty));
        DetachCommand = new RelayCommand(Detach, () => !IsWindowed);
        DockCommand = new RelayCommand(Dock, () => IsWindowed && SupportsDocking);
        ToggleDockCommand = new RelayCommand(() =>
        {
            if (IsWindowed && !SupportsDocking)
            {
                return; // Phase 6.4.1: a window-only widget (Probe Launcher) stays in its window
            }

            if (IsWindowed)
            {
                Dock();
            }
            else
            {
                Detach();
            }
        });
        MinimizeCommand = new RelayCommand(() => IsMinimized = true, () => IsWindowed && !IsMinimized);
        PinCommand = new RelayCommand(() => IsPinned = !IsPinned, () => IsWindowed);
        CloseCommand = new RelayCommand(RequestClose);
        TogglePresentationModeCommand = new RelayCommand(
            () => PresentationMode = IsAdvanced ? ModulePresentationMode.Simple : ModulePresentationMode.Advanced,
            () => SupportsPresentationModes);
    }

    // ----- r5.2: Simple / Advanced presentation (same live instance: nothing restarts, nothing is sent) -------------

    private ModulePresentationMode _presentationMode = ModulePresentationMode.Simple;

    /// <summary>r5.2: the module offers Simple and Advanced views (the header shows the toggle). Default: no.</summary>
    public virtual bool SupportsPresentationModes => false;

    /// <summary>
    /// r5.2: current presentation. Changing it only changes the view: the same view model, settings, drafts, interface
    /// selection, leases, histories and monitoring state continue. Ignored by modules without modes.
    /// </summary>
    public ModulePresentationMode PresentationMode
    {
        get => _presentationMode;
        set
        {
            if (!SupportsPresentationModes || _presentationMode == value)
            {
                return;
            }

            _presentationMode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsAdvanced));
            OnPropertyChanged(nameof(IsSimple));
            OnPropertyChanged(nameof(PresentationModeToolTip));
            OnPropertyChanged(PresentationProperty); // saved with the window state, like the other presentation memories
        }
    }

    public bool IsAdvanced => _presentationMode == ModulePresentationMode.Advanced;

    public bool IsSimple => _presentationMode == ModulePresentationMode.Simple;

    public string PresentationModeToolTip => IsAdvanced
        ? "Advanced view (analyze and configure). Switch to Simple view (observe and understand)"
        : "Simple view (observe and understand). Switch to Advanced view (analyze and configure)";

    /// <summary>r5.2: header toggle Simple ⇄ Advanced.</summary>
    public RelayCommand TogglePresentationModeCommand { get; }

    /// <summary>Stable module id (type for singletons, "ip:&lt;guid&gt;" for IP instances).</summary>
    public abstract string Id { get; }

    /// <summary>Stable module type ("accessPoint", "ipConfiguration").</summary>
    public abstract string TypeId { get; }

    public abstract string Title { get; }

    /// <summary>Remembered Workspace destination (kept while the widget is in a window or hidden).</summary>
    public abstract DockZone Zone { get; set; }

    /// <summary>
    /// Presented in its own desktop window (shown or minimised; possibly hidden, see <see cref="IsHidden"/>). Setting it
    /// is an explicit hosting change: true = genuinely detached window, false = docked in its zone (both un-hide).
    /// </summary>
    public bool IsFloating
    {
        get => _isFloating;
        set => SetPresentation(value, recalled: false, hidden: false, minimized: value && _isMinimized && !_isHidden);
    }

    /// <summary>Phase 6.3.2-a1: the window presents a Workspace-assigned widget (recalled from the collapsed shell).</summary>
    public bool IsRecalled => _isFloating && _isRecalled;

    /// <summary>Phase 6.3.2-a1: genuinely detached (independent floating hosting until explicitly docked).</summary>
    public bool IsDetached => _isFloating && !_isRecalled;

    /// <summary>Phase 6.3.2-a1: open and running but presented nowhere (Hide / toggle; not Close).</summary>
    public bool IsHidden => _isHidden;

    /// <summary>Shown in its own window now (the window host keeps exactly one window while this is true).</summary>
    public bool IsWindowed => _isFloating && !_isHidden;

    /// <summary>In its Workspace zone (seen while the shell is expanded).</summary>
    public bool IsDockedPresentation => !_isFloating && !_isHidden;

    /// <summary>
    /// Phase 6.3.2-a1: visibly presented right now — a shown, not minimised window, or docked while the Workspace is
    /// expanded. What the Pulse Dock toggles test.
    /// </summary>
    public bool IsVisiblyPresented => (IsWindowed && !_isMinimized) || (IsDockedPresentation && !_isCompactMode);

    /// <summary>Window minimised (still running). Not Close, not Hide. Only a window can be minimised.</summary>
    public bool IsMinimized
    {
        get => _isMinimized;
        set
        {
            if (value && !IsWindowed)
            {
                return; // no window: Minimize is a window-only action
            }

            if (_isMinimized != value)
            {
                SetPresentation(_isFloating, _isRecalled, _isHidden, value);
            }
        }
    }

    /// <summary>
    /// The Pulse shell is collapsed (Pulse Dock; also while it is hidden in the tray). Set by the application for every
    /// module at once. Phase 6.3.2-a1: it changes no presentation — it only decides how an explicit Show recalls a
    /// Workspace-assigned widget and whether a docked widget is currently seen.
    /// </summary>
    public bool IsCompactMode => _isCompactMode;

    /// <summary>Last desktop window bounds (DIPs), one memory for every window of this widget; null: first placement.</summary>
    public WindowBounds? Bounds { get; set; }

    /// <summary>
    /// 6.5-r2 — the module's window state in the common contract (presentation, pin, desktop placement). What every
    /// module saves; restored with <see cref="ApplyWindowState"/>.
    /// </summary>
    public ModuleWindowState WindowState => new(_isFloating, _isRecalled, _isHidden, _isMinimized, _isPinned, Bounds)
    {
        Mode = SupportsPresentationModes ? _presentationMode : null,
    };

    /// <summary>
    /// 6.5-r2 — restores a saved window state (start-up, configuration restore, reopening) without activation. The
    /// state is normalised for this module type first (a window-only module is always a detached window).
    /// </summary>
    /// <param name="state">Saved state.</param>
    public void ApplyWindowState(ModuleWindowState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var normalized = state.Normalized(SupportsDocking);
        IsPinned = normalized.Pinned;
        Bounds = normalized.Bounds;
        if (SupportsPresentationModes && state.Mode is { } mode)
        {
            PresentationMode = mode; // r5.2: recorded (or migrated) mode; none recorded: the default (Simple) is kept
        }

        LoadPresentation(normalized.Floating, normalized.Recalled, normalized.Hidden, normalized.Minimized);
    }

    /// <summary>Presentation (floating, recalled, hidden, minimised) changed: the application saves it.</summary>
    public const string PresentationProperty = "Presentation";

    /// <summary>Restores a saved presentation (start-up, configuration restore, layout sync) without activation.</summary>
    internal void LoadPresentation(bool floating, bool recalled, bool hidden, bool minimized) =>
        SetPresentation(floating, floating && recalled, hidden, floating && !hidden && minimized);

    private void SetPresentation(bool floating, bool recalled, bool hidden, bool minimized)
    {
        recalled = floating && recalled;
        minimized = floating && !hidden && minimized;
        if (_isFloating == floating && _isRecalled == recalled && _isHidden == hidden && _isMinimized == minimized)
        {
            return;
        }

        _isFloating = floating;
        _isRecalled = recalled;
        _isHidden = hidden;
        _isMinimized = minimized;
        OnPropertyChanged(nameof(IsFloating));
        OnPropertyChanged(nameof(IsRecalled));
        OnPropertyChanged(nameof(IsDetached));
        OnPropertyChanged(nameof(IsHidden));
        OnPropertyChanged(nameof(IsMinimized));
        OnPropertyChanged(nameof(IsDockedPresentation));
        OnPropertyChanged(nameof(IsVisiblyPresented));
        OnPropertyChanged(PresentationProperty);
        OnPlacementChanged();
        RaiseHeader();
    }

    /// <summary>Records the shell mode (application, every module at once). Never changes the presentation.</summary>
    internal void SetMode(bool compact)
    {
        if (_isCompactMode == compact)
        {
            return;
        }

        _isCompactMode = compact;
        OnPropertyChanged(nameof(IsCompactMode));
        OnPropertyChanged(nameof(IsVisiblyPresented));
        OnPropertyChanged(nameof(Placement)); // tooltips and launcher wording only
    }

    /// <summary>Hide (Pulse Dock toggle): open and running, presented nowhere. Draft, monitoring and memories kept.</summary>
    public void Hide() => SetPresentation(_isFloating, _isRecalled, hidden: true, minimized: false);

    /// <summary>
    /// Phase 6.3.2-a1 explicit Show (Pulse Dock, flyout, tray, reopening): a detached widget — its window at its
    /// remembered bounds; a window already shown — restored and brought forward; a Workspace-assigned widget — in its
    /// zone while the Workspace is expanded, otherwise recalled as a window (its zone is kept). Never expands the shell.
    /// </summary>
    /// <param name="activate">Bring a window to the foreground.</param>
    /// <returns>True when the widget is now docked in its zone (the application may bring it into view).</returns>
    public bool Show(bool activate = true)
    {
        if (!SupportsDocking)
        {
            SetPresentation(true, recalled: false, hidden: false, minimized: false); // window-only widget
        }
        else if (_isFloating && (!_isRecalled || !_isHidden || _isCompactMode))
        {
            SetPresentation(true, _isRecalled, hidden: false, minimized: false); // detached, or a recalled window
        }
        else if (_isCompactMode)
        {
            SetPresentation(true, recalled: true, hidden: false, minimized: false); // recalled from the collapsed shell
        }
        else
        {
            SetPresentation(false, recalled: false, hidden: false, minimized: false); // back in its zone
            return true;
        }

        if (activate)
        {
            RequestWindowActivation();
        }

        return false;
    }

    /// <summary>Pulse Dock toggle: visibly presented → hidden; otherwise <see cref="Show"/>.</summary>
    /// <returns>True when the widget is now shown.</returns>
    public bool Toggle()
    {
        if (IsVisiblyPresented)
        {
            Hide();
            return false;
        }

        Show();
        return true;
    }

    /// <summary>Floating window always on top. Kept across minimise / restore and dock / detach.</summary>
    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (SetProperty(ref _isPinned, value))
            {
                OnPropertyChanged(nameof(PinToolTip));
            }
        }
    }

    /// <summary>Launcher state of an open module.</summary>
    public ModulePlacement Placement => _isHidden ? ModulePlacement.Hidden
        : !_isFloating ? ModulePlacement.Docked
        : _isMinimized ? ModulePlacement.Minimized
        : ModulePlacement.Visible;

    public RelayCommand SettingsCommand { get; }

    public RelayCommand DetachCommand { get; }

    public RelayCommand DockCommand { get; }

    /// <summary>Header Dock / Detach button (one button, icon and tooltip follow <see cref="IsWindowed"/>).</summary>
    public RelayCommand ToggleDockCommand { get; }

    public RelayCommand MinimizeCommand { get; }

    public RelayCommand PinCommand { get; }

    public RelayCommand CloseCommand { get; }

    public string DockToolTip => !SupportsDocking
        ? "This widget stays in its own window (Workspace docking is not available for it)"
        : IsWindowed
        ? "Dock: put this module into Pulse Workspace (Pulse Workspace is shown)"
        : "Detach: open this module in its own window";

    public string MinimizeToolTip => IsWindowed
        ? "Minimize this window (keeps running; restore it from Pulse Dock, the tray or the taskbar)"
        : "Minimize is for detached windows only (docked modules stay in Pulse Workspace)";

    public string PinToolTip => !IsWindowed
        ? "Always on top is for detached windows only"
        : IsPinned ? "Unpin: stop keeping this window on top" : "Pin: keep this window on top of other windows";

    /// <summary>The header's settings button: the view opens this module's own settings (no global dialog).</summary>
    public event EventHandler? SettingsRequested;

    /// <summary>"Move to" menu.</summary>
    public event EventHandler<DockZone>? MoveRequested;

    /// <summary>Close (after <see cref="TryPrepareClose"/> agreed): the application releases the module.</summary>
    public event EventHandler? HideRequested;

    /// <summary>Docked by the user: the application shows the Workspace (it may have been hidden).</summary>
    public event EventHandler? DockRequested;

    /// <summary>
    /// Phase 6.2.1: an explicit user action asks for this module's floating window in the foreground (Detach, Launcher,
    /// tray recall). Never raised by reads, polls, notifications, layout restore or Pin; the view decides how to activate.
    /// </summary>
    public event EventHandler? WindowActivationRequested;

    /// <summary>Asks the view for the window in the foreground (only meaningful while shown in a window in this mode).</summary>
    public void RequestWindowActivation()
    {
        if (IsWindowed)
        {
            WindowActivationRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Launcher / tray: shows a minimised window again and brings it forward. Pin, bounds and state are kept.</summary>
    public void Restore()
    {
        IsMinimized = false;
        RequestWindowActivation();
    }

    /// <summary>Close requested by the header or the Launcher: released only if the module agrees.</summary>
    public void RequestClose()
    {
        if (TryPrepareClose())
        {
            HideRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Last word before Close: a module refuses while a privileged operation runs and asks before discarding unsaved
    /// work. Default: always allowed.
    /// </summary>
    protected virtual bool TryPrepareClose() => true;

    /// <summary>Placement changed (docked ⇄ floating): derived modules refresh their own commands.</summary>
    protected virtual void OnPlacementChanged()
    {
    }

    protected void RaiseMoveRequested(DockZone zone) => MoveRequested?.Invoke(this, zone);

    /// <summary>Phase 6.3: moves (docks) this module into a zone of the Dynamic Workspace ("Move to" menu, keyboard).</summary>
    /// <param name="zone">Zone id.</param>
    public void MoveTo(DockZone zone)
    {
        if (zone.IsValid)
        {
            MoveToCore(zone);
        }
    }

    /// <summary>Default: asks the workspace (which docks a floating module there).</summary>
    protected virtual void MoveToCore(DockZone zone)
    {
        if (SupportsDocking)
        {
            RaiseMoveRequested(zone);
        }
    }

    /// <summary>
    /// Phase 6.4.1: false for a window-only widget (Probe Launcher): it floats independently; Dock, Move to and
    /// recall-into-zone are not offered. Default: true (Access Point, IP instances).
    /// </summary>
    protected virtual bool SupportsDocking => true;

    /// <summary>Phase 6.4.1: whether Dock / Move to are offered (menus bind to it).</summary>
    public bool CanDock => SupportsDocking;

    /// <summary>r5.1 (UX-02): window sizing policy of this module type (default: height follows the content).</summary>
    public virtual ModuleSizing Sizing => ModuleSizing.Default;

    private WidgetMetrics? _metrics;

    /// <summary>Phase 6.3.1: declared widths of this module type (heights are measured by the view).</summary>
    protected virtual WidgetMetrics DeclaredMetrics => new(260, 160, 340, 240);

    /// <summary>Phase 6.3.1: current layout metrics (declared widths, last measured heights).</summary>
    public WidgetMetrics Metrics => _metrics ?? DeclaredMetrics;

    /// <summary>Raised when the measured content size changes (the workspace updates its zone minimums).</summary>
    public event EventHandler? MetricsChanged;

    /// <summary>6.5-m3: the declared metrics changed (e.g. another presentation mode): measured heights are forgotten.</summary>
    protected void ResetMetrics()
    {
        _metrics = null;
        MetricsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Phase 6.3.1: the view reports the content height at the minimum and preferred widths (DIPs). Changes under 1 DIP
    /// are ignored so layout passes cannot feed back into each other.
    /// </summary>
    public void ReportMeasuredHeights(double minHeight, double preferredHeight)
    {
        if (!double.IsFinite(minHeight) || !double.IsFinite(preferredHeight) || minHeight <= 0)
        {
            return;
        }

        var current = Metrics;
        var next = current with { MinHeight = Math.Ceiling(minHeight), PreferredHeight = Math.Ceiling(Math.Max(minHeight, preferredHeight)) };
        if (Math.Abs(next.MinHeight - current.MinHeight) >= 1 || Math.Abs(next.PreferredHeight - current.PreferredHeight) >= 1)
        {
            _metrics = next;
            MetricsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private IReadOnlyList<ZoneChoice> _zoneChoices = [];

    /// <summary>Phase 6.3: "Move to" entries — one per zone of the current workspace topology (set by the workspace).</summary>
    public IReadOnlyList<ZoneChoice> ZoneChoices { get => _zoneChoices; internal set => SetProperty(ref _zoneChoices, value ?? Array.Empty<ZoneChoice>()); }

    /// <summary>Explicit Detach (header, drag out): a genuinely detached window at its remembered desktop bounds.</summary>
    private void Detach()
    {
        SetPresentation(true, recalled: false, hidden: false, minimized: false); // same view model, draft and monitoring
        RequestWindowActivation();
    }

    /// <summary>
    /// Explicit Dock (header, redock gesture): docked in its remembered zone (one visual host: the window closes) and the
    /// Workspace is shown. The desktop bounds are kept for a later Detach or recall.
    /// </summary>
    private void Dock()
    {
        if (!SupportsDocking)
        {
            return;
        }

        SetPresentation(false, recalled: false, hidden: false, minimized: false);
        DockRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseHeader()
    {
        OnPropertyChanged(nameof(Placement));
        OnPropertyChanged(nameof(DockToolTip));
        OnPropertyChanged(nameof(MinimizeToolTip));
        OnPropertyChanged(nameof(PinToolTip));
        OnPropertyChanged(nameof(IsWindowed));
        DetachCommand.RaiseCanExecuteChanged();
        DockCommand.RaiseCanExecuteChanged();
        MinimizeCommand.RaiseCanExecuteChanged();
        PinCommand.RaiseCanExecuteChanged();
    }
}
