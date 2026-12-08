using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using EvaPulse.Presentation.IpConfig;

namespace EvaPulse.Presentation.Workspace;

/// <summary>
/// Phase 6.2.2 — desktop state of the application windows and the start-up policy, saved in the "desktop" section
/// (independent of the monitoring settings and of the workspace layout).
/// </summary>
/// <remarks>
/// Fresh start (no settings at all): Pulse Dock only — no Pulse Workspace, no instrument, no extra probe.
/// Existing users (a "workspace" section but no "desktop" section, i.e. before Phase 6.2.2): <see cref="ForExistingUser"/>
/// keeps their previous behaviour (Workspace shown, what was open reopens) so nothing disappears silently.
/// </remarks>
public sealed record DesktopLayout
{
    /// <summary>Phase 6.3.2: most compact-mode presentations read (legacy, for the 6.3.2-a1 migration).</summary>
    public const int MaxCompactEntries = 64;

    /// <summary>
    /// Phase 6.3.2 legacy — the separate compact-mode memory (per widget identity "accessPoint", "ip:&lt;ADAPTER-ID&gt;").
    /// Phase 6.3.2-a1: read only, merged once into the single presentation memory of the "workspace" section
    /// (<see cref="PresentationMigration"/>) and no longer written. Empty when there is nothing to migrate.
    /// </summary>
    public IReadOnlyDictionary<string, CompactPresentation> Compact { get; init; } = new Dictionary<string, CompactPresentation>();

    /// <summary>Identity of an IP instance in the legacy compact memory: "ip:" + adapter id in upper case.</summary>
    public static string IpKey(string? adapterId) => "ip:" + (adapterId ?? "?").ToUpperInvariant();

    /// <summary>Pulse Dock (the compact launcher) shown.</summary>
    public bool LauncherVisible { get; init; } = true;

    /// <summary>Launcher always on top.</summary>
    public bool LauncherPinned { get; init; }

    /// <summary>Launcher position (DIPs), or null (placed at the top of the primary work area).</summary>
    public WindowBounds? LauncherBounds { get; init; }

    /// <summary>
    /// Pulse Workspace shown in this session (saved for "Restore previous session"). False = desktop-only use.
    /// Phase 6.2.2-a4: with the unified Pulse shell this is the <b>expanded</b> mode of the one shell window; it implies
    /// <see cref="LauncherVisible"/> (the shell is shown).
    /// </summary>
    public bool WorkspaceVisible { get; init; }

    /// <summary>Phase 6.2.2-a4: last normal (restored) bounds of the expanded shell, or null (default size, centred).</summary>
    public WindowBounds? ExpandedBounds { get; init; }

    /// <summary>Phase 6.2.2-a4: the expanded shell was maximized (within the monitor work area). Default: maximized.</summary>
    public bool ExpandedMaximized { get; init; } = true;

    /// <summary>Start option: open Pulse Workspace at start-up (off by default: Pulse Dock only).</summary>
    public bool StartWithWorkspace { get; init; }

    /// <summary>
    /// Start option "Restore previous session" (off by default): reopen the instruments that were open, with their
    /// placement, minimised and pinned state, and the Workspace visibility of the last session.
    /// </summary>
    public bool RestoreSession { get; init; }

    /// <summary>
    /// Start option "Restore saved layout" (on by default): keep saved zone sizes, zones, window positions and pins for
    /// instruments when they are opened. Never opens a closed instrument by itself. Off: default placement.
    /// </summary>
    public bool RestoreLayout { get; init; } = true;

    public static DesktopLayout Default { get; } = new();

    /// <summary>Migration for settings written before Phase 6.2.2: Workspace at start-up and the previous session reopened.</summary>
    public static DesktopLayout ForExistingUser { get; } = new() { WorkspaceVisible = true, StartWithWorkspace = true, RestoreSession = true };

    /// <summary>Pulse Workspace shown at start-up under this policy.</summary>
    public bool WorkspaceAtStart => StartWithWorkspace || (RestoreSession && WorkspaceVisible);

    /// <summary>Never start with nothing reachable but the tray: Pulse Dock is shown when the Workspace would not be.</summary>
    public DesktopLayout Recovered() => !LauncherVisible && !WorkspaceAtStart ? this with { LauncherVisible = true } : this;

    public JsonObject ToJson() => new()
    {
        ["version"] = 3, // Phase 6.3.2-a1: no separate compact memory any more (merged into the workspace section)
        ["launcherVisible"] = LauncherVisible,
        ["launcherPinned"] = LauncherPinned,
        ["launcherBounds"] = IpInstanceJson.BoundsJson(LauncherBounds),
        ["workspaceVisible"] = WorkspaceVisible,
        ["startWithWorkspace"] = StartWithWorkspace,
        ["restoreSession"] = RestoreSession,
        ["restoreLayout"] = RestoreLayout,
        ["expandedBounds"] = IpInstanceJson.BoundsJson(ExpandedBounds),
        ["expandedMaximized"] = ExpandedMaximized,
    };

    private static Dictionary<string, CompactPresentation>? ReadCompact(JsonNode? node, ref bool bad)
    {
        if (node is null)
        {
            return null;
        }

        var result = new Dictionary<string, CompactPresentation>(StringComparer.Ordinal);
        if (node is not JsonObject root || root["widgets"] is not JsonObject widgets)
        {
            bad = true;
            return result;
        }

        foreach (var (key, value) in widgets.Take(MaxCompactEntries))
        {
            if (key.Length is 0 or > 80 || value is not JsonObject w)
            {
                bad = true;
                continue;
            }

            var visible = w["visible"] is JsonValue v && v.TryGetValue(out bool shown) && shown;
            var minimized = w["minimized"] is JsonValue m && m.TryGetValue(out bool min) && min;
            var bounds = w["bounds"] is JsonObject b ? WorkspaceLayout.ReadBounds(b) : null;
            result[key] = new CompactPresentation(visible, visible && minimized, bounds);
        }

        return result;
    }

    /// <summary>Reads the "desktop" section; anything missing or invalid falls back to the default, with a warning.</summary>
    public static DesktopLayout FromJson(JsonNode? node, ICollection<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(warnings);
        if (node is null)
        {
            return Default;
        }

        if (node is not JsonObject root)
        {
            warnings.Add("Desktop layout: the saved values are not valid; the defaults are used.");
            return Default;
        }

        var bad = false;
        bool Flag(string name, bool fallback)
        {
            if (root[name] is not JsonValue v)
            {
                return fallback;
            }

            if (v.TryGetValue(out bool b))
            {
                return b;
            }

            bad = true;
            return fallback;
        }

        var layout = new DesktopLayout
        {
            LauncherVisible = Flag("launcherVisible", true),
            LauncherPinned = Flag("launcherPinned", false),
            WorkspaceVisible = Flag("workspaceVisible", false),
            StartWithWorkspace = Flag("startWithWorkspace", false),
            RestoreSession = Flag("restoreSession", false),
            RestoreLayout = Flag("restoreLayout", true),
            LauncherBounds = root["launcherBounds"] is JsonObject b ? WorkspaceLayout.ReadBounds(b) : null,
            ExpandedBounds = root["expandedBounds"] is JsonObject e ? WorkspaceLayout.ReadBounds(e) : null,
            ExpandedMaximized = Flag("expandedMaximized", true),
        };
        if (ReadCompact(root["compact"], ref bad) is { } compact)
        {
            layout = layout with { Compact = compact }; // Phase 6.3.2 file: merged once by PresentationMigration
        }

        if (bad)
        {
            warnings.Add("Desktop layout: some saved values were invalid and were replaced by defaults.");
        }

        return layout.Recovered();
    }
}

/// <summary>
/// Phase 6.2.2 — lightweight description of an instrument type for Pulse Dock: name, icon, capabilities and how many
/// instances may exist. Describing a module constructs nothing; the application opens (instantiates) it on demand.
/// 6.5-r3: renamed from ModuleDescriptor (the Pulse Dock launcher catalogue); module types themselves are described by
/// <see cref="EvaPulse.Presentation.Modules.ModuleDescriptor"/> in the module registry.
/// </summary>
/// <param name="TypeId">Stable type id (also the layout id).</param>
/// <param name="Name">Display name.</param>
/// <param name="IconKey">Vector icon resource.</param>
/// <param name="MultipleInstances">One instance per interface (IP) or a single instance (Access Point).</param>
/// <param name="Capabilities">One line for tooltips and documentation.</param>
public sealed record InstrumentDescriptor(string TypeId, string Name, string IconKey, bool MultipleInstances, string Capabilities)
{
    public static InstrumentDescriptor AccessPoint { get; } = new(WorkspaceLayout.AccessPointModuleId, "Access Point", "Icon.Wifi", false,
        "Connected Wi-Fi access point: signal, band, channel, names, roaming history.");

    public static InstrumentDescriptor IpConfiguration { get; } = new(WorkspaceLayout.IpConfigurationModuleId, "IP Configuration", "Icon.Network", true,
        "One interface: live IPv4 state, reviewed static / DHCP changes, ping, profiles.");

    /// <summary>Instruments available in this version (future ones are added here, not as working placeholders).</summary>
    public static IReadOnlyList<InstrumentDescriptor> All { get; } = [AccessPoint, IpConfiguration];
}

/// <summary>Phase 6.3.2 (legacy, read for the 6.3.2-a1 migration only): compact-mode presentation of one widget.</summary>
/// <param name="Visible">Its compact window is shown (hidden: still open and running).</param>
/// <param name="Minimized">Shown but minimised.</param>
/// <param name="Bounds">Last normal bounds (DIPs), or null: first placement below Pulse Dock.</param>
public sealed record CompactPresentation(bool Visible, bool Minimized, WindowBounds? Bounds);

/// <summary>What an explicit tray double-click brings forward.</summary>
public enum TrayTarget
{
    /// <summary>
    /// Phase 6.2.2-a3: Pulse Dock, always (whatever is open, detached, docked or hidden). Supersedes the Package 1 and
    /// 6.2.2 instrument / Workspace routing. Instruments are recalled from Pulse Dock; the Workspace from its tile or
    /// the tray menu.
    /// </summary>
    Launcher,
}

/// <summary>One instrument in the Launcher: an open module, or a closed one that can be opened explicitly.</summary>
public sealed class LauncherItem : ObservableObject
{
    private ModulePlacement _placement;
    private string _title = string.Empty;
    private string _stateText = string.Empty;

    internal LauncherItem(string key, string typeId, Action<LauncherItem> activate, Action<LauncherItem> close)
    {
        Key = key;
        TypeId = typeId;
        ActivateCommand = new RelayCommand(() => activate(this));
        CloseCommand = new RelayCommand(() => close(this), () => Module is not null);
    }

    /// <summary>Stable identity (module id, or "closed:" + interface for a remembered IP instance).</summary>
    public string Key { get; }

    /// <summary>"accessPoint" or "ipConfiguration" (icon).</summary>
    public string TypeId { get; }

    public bool IsAccessPoint => TypeId == WorkspaceLayout.AccessPointModuleId;

    /// <summary>The open module (null while closed).</summary>
    public HostedModule? Module { get; private set; }

    /// <summary>Interface of a remembered closed IP instance.</summary>
    public string? AdapterId { get; private set; }

    public string Title { get => _title; private set => SetProperty(ref _title, value); }

    /// <summary>Phase 6.2.2-a3: icon of the item (Access Point, or the interface type of an IP instance).</summary>
    public string IconKey { get; private set; } = "Icon.Network";

    /// <summary>Phase 6.2.2-a3: interface type in words for IP items ("Ethernet", "Wi-Fi", "VPN / tunnel"…).</summary>
    public string TypeLabel { get; private set; } = string.Empty;

    public bool IsClosed => Placement == ModulePlacement.Closed;

    /// <summary>Phase 6.2.2-a2: short tile label ("Access Point", or the interface name of an IP instance).</summary>
    public string ShortLabel => IsAccessPoint ? InstrumentDescriptor.AccessPoint.Name
        : Title.StartsWith("IP — ", StringComparison.Ordinal) ? Title["IP — ".Length..]
        : "IP";

    public ModulePlacement Placement { get => _placement; private set => SetProperty(ref _placement, value); }

    /// <summary>"Docked", "Window", "Hidden", "Minimized", "Closed" (also the accessible state; presentation, not network health).</summary>
    public string StateText { get => _stateText; private set => SetProperty(ref _stateText, value); }

    public string ToolTip => Placement switch
    {
        ModulePlacement.Docked when Module is { IsCompactMode: true } => $"{Title} — docked in Pulse Workspace (collapsed). Click: show it in its own window here (its zone is kept).",
        ModulePlacement.Docked => $"{Title} — docked in Pulse Workspace. Click: hide it (keeps running).",
        ModulePlacement.Visible => $"{Title} — open in its own window. Click: hide it (keeps running).",
        ModulePlacement.Minimized => $"{Title} — minimized (still running). Click: restore it.",
        ModulePlacement.Hidden => $"{Title} — hidden (still running). Click: show it.",
        _ => $"{Title} — closed. Click: open it.",
    };

    public string AutomationName => string.IsNullOrEmpty(TypeLabel) ? $"{Title}, {StateText}" : $"{Title}, {TypeLabel}, {StateText}";

    /// <summary>Phase 6.3.2-a1 click: open (closed); otherwise show / hide this one widget (toggle; never Close).</summary>
    public RelayCommand ActivateCommand { get; }

    /// <summary>Context menu: Close (same safeguards as the module's own Close).</summary>
    public RelayCommand CloseCommand { get; }

    internal void Set(HostedModule? module, string title, ModulePlacement placement, string? adapterId = null, string? iconKey = null, string? typeLabel = null)
    {
        Module = module;
        IconKey = iconKey ?? (IsAccessPoint ? "Icon.Wifi" : "Icon.Network");
        TypeLabel = typeLabel ?? string.Empty;
        OnPropertyChanged(nameof(IconKey));
        OnPropertyChanged(nameof(TypeLabel));
        AdapterId = adapterId;
        Title = title;
        OnPropertyChanged(nameof(ShortLabel));
        Placement = placement;
        StateText = placement switch
        {
            ModulePlacement.Docked => "Docked",
            ModulePlacement.Visible => "Window",
            ModulePlacement.Minimized => "Minimized",
            ModulePlacement.Hidden => "Hidden",
            _ => "Closed",
        };
        OnPropertyChanged(nameof(IsClosed));
        OnPropertyChanged(nameof(ToolTip));
        OnPropertyChanged(nameof(AutomationName));
        CloseCommand.RaiseCanExecuteChanged();
    }
}

/// <summary>
/// Phase 6.2.2 — Pulse Dock (compact launcher): every instrument with its state, the explicit "add IP instance" control, and the
/// Workspace show / hide toggle. Clicking an item never closes it; Close is an explicit context action.
/// </summary>
public sealed class LauncherViewModel : ObservableObject
{
    private readonly MainViewModel _main;

    internal LauncherViewModel(MainViewModel main)
    {
        _main = main;
        AddIpCommand = new RelayCommand(() => _main.AddIpInstance(null, null));
        ToggleWorkspaceCommand = new RelayCommand(() => _main.IsWorkspaceVisible = !_main.IsWorkspaceVisible);
        HideCommand = new RelayCommand(() => _main.IsLauncherVisible = false);
        PinCommand = new RelayCommand(() => _main.IsLauncherPinned = !_main.IsLauncherPinned);
        IpTileCommand = new RelayCommand(() =>
        {
            if (!_main.ToggleIpFamily())
            {
                IpFlyoutRequested?.Invoke(this, EventArgs.Empty); // nothing open: the list with "Add new IP…", never an arbitrary new instance
            }
        });
        OpenIpFlyoutCommand = new RelayCommand(() => IpFlyoutRequested?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>Access Point first, then the IP instances (open, then remembered closed ones).</summary>
    public ObservableCollection<LauncherItem> Items { get; } = [];

    // ----- Phase 6.2.2-a3: one tile per module type -------------------------------------------------------------

    /// <summary>The Access Point tile.</summary>
    public LauncherItem? AccessPointItem => Find(WorkspaceLayout.AccessPointModuleId);

    /// <summary>
    /// The IP Configuration flyout (Phase 6.2.2-a4): open instances only (Window / Docked / Minimized); a closed instance
    /// leaves the list at once. Remembered closed placements are reused through "Add new IP…" (never listed here). The
    /// tile itself never widens with the number of interfaces.
    /// </summary>
    public ObservableCollection<LauncherItem> IpItems { get; } = [];

    /// <summary>Open IP instances.</summary>
    public int IpOpenCount => IpItems.Count(i => i.Module is not null);

    /// <summary>Count badge on the IP tile ("" when none is open).</summary>
    public string IpCountText => IpOpenCount == 0 ? string.Empty : IpOpenCount.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Aggregate instance state of the IP tile (never network health): Window if one is in its own window, else Docked,
    /// else Minimized; Closed when none is open.
    /// </summary>
    public ModulePlacement IpTilePlacement =>
        IpItems.Any(i => i.Placement == ModulePlacement.Visible) ? ModulePlacement.Visible
        : IpItems.Any(i => i.Placement == ModulePlacement.Docked) ? ModulePlacement.Docked
        : IpItems.Any(i => i.Placement == ModulePlacement.Minimized) ? ModulePlacement.Minimized
        : IpItems.Any(i => i.Placement == ModulePlacement.Hidden) ? ModulePlacement.Hidden
        : ModulePlacement.Closed;

    /// <summary>Phase 6.3.2-a1: open IP instances visibly presented now (shown window, or docked in the expanded Workspace).</summary>
    public int IpVisibleCount => IpItems.Count(i => i.Module is { IsVisiblyPresented: true });

    /// <summary>Phase 6.3.2-a1: the IP family is visible (at least one instance shown) — the tile's separate visible-state cue.</summary>
    public bool IsIpFamilyVisible => IpVisibleCount > 0;

    /// <summary>"2 shown" / "hidden" under the count (text, not colour only); empty when none is open.</summary>
    public string IpVisibleText => IpOpenCount == 0 ? string.Empty
        : IpVisibleCount == 0 ? "hidden"
        : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{IpVisibleCount} shown");

    /// <summary>"IP Configuration, 3 open, 2 shown: 1 window, 1 docked, 1 hidden" (accessible name and tooltip start).</summary>
    public string IpTileAutomationName
    {
        get
        {
            var open = IpItems.Where(i => i.Module is not null).ToList();
            if (open.Count == 0)
            {
                return "IP Configuration, none open";
            }

            var parts = new[] { (ModulePlacement.Visible, "window"), (ModulePlacement.Docked, "docked"), (ModulePlacement.Minimized, "minimized"), (ModulePlacement.Hidden, "hidden") }
                .Select(p => (Count: open.Count(i => i.Placement == p.Item1), Name: p.Item2))
                .Where(p => p.Count > 0)
                .Select(p => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{p.Count} {p.Name}"));
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"IP Configuration, {open.Count} open, {IpVisibleCount} shown: {string.Join(", ", parts)}");
        }
    }

    public string IpTileToolTip => IpTileAutomationName + ". Click: "
        + (IpOpenCount == 0 ? "choose or add an interface." : IpVisibleCount > 0 ? "hide every IP instance (they keep running)." : "show every IP instance.")
        + " Chevron: each interface on its own, and Add new IP…";

    /// <summary>
    /// Phase 6.3.2-a1 tile click: family-wide show / hide of the existing IP instances (any visible → hide all; none
    /// visible → show all); with none open, the flyout (no arbitrary new instance). Never closes, never touches the network.
    /// </summary>
    public RelayCommand IpTileCommand { get; }

    /// <summary>Chevron / context menu / keyboard: opens the IP flyout.</summary>
    public RelayCommand OpenIpFlyoutCommand { get; }

    /// <summary>The view opens the IP flyout under the tile.</summary>
    public event EventHandler? IpFlyoutRequested;

    /// <summary>"Add new IP…": the existing add flow (next free interface; an interface already open is shown instead of a duplicate).</summary>
    public RelayCommand AddIpCommand { get; }

    public RelayCommand ToggleWorkspaceCommand { get; }

    /// <summary>Hides the Launcher (not Quit; the tray menu shows it again).</summary>
    public RelayCommand HideCommand { get; }

    public RelayCommand PinCommand { get; }

    /// <summary>Instrument types Pulse Dock can open (lightweight descriptors: nothing is constructed until opened).</summary>
    public IReadOnlyList<InstrumentDescriptor> Registry => InstrumentDescriptor.All;

    // Start-up options (Pulse Dock settings menu).
    public bool StartWithWorkspace { get => _main.StartWithWorkspace; set => _main.StartWithWorkspace = value; }

    public bool RestoreSession { get => _main.RestoreSession; set => _main.RestoreSession = value; }

    public bool RestoreLayout { get => _main.RestoreLayout; set => _main.RestoreLayout = value; }

    public bool IsWorkspaceVisible => _main.IsWorkspaceVisible;

    /// <summary>Phase 6.2.2-a4: the unified shell's global actions (monitoring, Classic view, settings, Quit) bind here.</summary>
    public MainViewModel Main => _main;

    public bool IsPinned => _main.IsLauncherPinned;

    public string WorkspaceToolTip => _main.IsWorkspaceVisible
        ? "Collapse to Pulse Dock (docked modules keep their place; instruments in their own windows stay open)"
        : "Expand to Pulse Workspace (the work area opens under Pulse Dock)";

    /// <summary>"Shown" / "Hidden" under the Workspace button (text, not colour only).</summary>
    public string WorkspaceStateText => _main.IsWorkspaceVisible ? "Shown" : "Hidden";

    public string WorkspaceAutomationName => $"Pulse Workspace, {WorkspaceStateText}";

    public string PinToolTip => _main.IsLauncherPinned ? "Unpin: stop keeping Pulse Dock on top" : "Pin: keep Pulse Dock on top of other windows";

    public LauncherItem? Find(string key) => Items.FirstOrDefault(i => i.Key == key);

    /// <summary>Updates a collection in place to match <paramref name="wanted"/> (no reset: focus and tiles are kept).</summary>
    private static void Reconcile(ObservableCollection<LauncherItem> target, List<LauncherItem> wanted)
    {
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(target[i]))
            {
                target.RemoveAt(i);
            }
        }

        for (var position = 0; position < wanted.Count; position++)
        {
            var index = target.IndexOf(wanted[position]);
            if (index < 0)
            {
                target.Insert(position, wanted[position]);
            }
            else if (index != position)
            {
                target.Move(index, position);
            }
        }
    }

    /// <summary>Rebuilds the item states in place (identity kept, no flicker, keyboard focus kept).</summary>
    internal void Sync()
    {
        var wanted = new List<(string Key, string Type, HostedModule? Module, string Title, ModulePlacement Placement, string? Adapter, string? Icon, string? TypeLabel)>();
        var ap = _main.AccessPoint;
        wanted.Add((ap.Id, ap.TypeId, _main.Workspace.IsAccessPointOpen ? ap : null, InstrumentDescriptor.AccessPoint.Name,
            _main.Workspace.IsAccessPointOpen ? ap.Placement : ModulePlacement.Closed, null, "Icon.Wifi", null));
        foreach (var instance in _main.IpInstances)
        {
            wanted.Add((instance.Id, instance.TypeId, instance, instance.Title, instance.Placement, instance.AdapterId, instance.AdapterIconKey, instance.AdapterTypeLabel));
        }

        foreach (var closed in _main.Workspace.Layout.ClosedIpInstances)
        {
            if (closed.AdapterId is { } adapterId && _main.AdapterInfo(adapterId) is { } info
                && !_main.IpInstances.Any(i => string.Equals(i.AdapterId, adapterId, StringComparison.OrdinalIgnoreCase)))
            {
                var kind = AdapterIcons.Classify(info);
                wanted.Add(("closed:" + adapterId.ToUpperInvariant(), WorkspaceLayout.IpConfigurationModuleId, null, "IP — " + info.Name, ModulePlacement.Closed, adapterId,
                    AdapterIcons.IconKey(kind), AdapterIcons.TypeLabel(kind)));
            }
        }

        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (!wanted.Any(w => w.Key == Items[i].Key))
            {
                Items.RemoveAt(i);
            }
        }

        for (var position = 0; position < wanted.Count; position++)
        {
            var w = wanted[position];
            var item = Find(w.Key);
            if (item is null)
            {
                item = new LauncherItem(w.Key, w.Type, _main.ActivateLauncherItem, _main.CloseLauncherItem);
                Items.Insert(position, item);
            }
            else if (Items.IndexOf(item) != position)
            {
                Items.Move(Items.IndexOf(item), position);
            }

            item.Set(w.Module, w.Title, w.Placement, w.Adapter, w.Icon, w.TypeLabel);
        }

        Reconcile(IpItems, Items.Where(i => !i.IsAccessPoint && i.Module is not null).ToList()); // a4: open instances only
        OnPropertyChanged(nameof(AccessPointItem));
        OnPropertyChanged(nameof(IpOpenCount));
        OnPropertyChanged(nameof(IpCountText));
        OnPropertyChanged(nameof(IpTilePlacement));
        OnPropertyChanged(nameof(IpVisibleCount));
        OnPropertyChanged(nameof(IsIpFamilyVisible));
        OnPropertyChanged(nameof(IpVisibleText));
        OnPropertyChanged(nameof(IpTileAutomationName));
        OnPropertyChanged(nameof(IpTileToolTip));

        OnPropertyChanged(nameof(IsWorkspaceVisible));
        OnPropertyChanged(nameof(WorkspaceToolTip));
        OnPropertyChanged(nameof(WorkspaceStateText));
        OnPropertyChanged(nameof(WorkspaceAutomationName));
        OnPropertyChanged(nameof(IsPinned));
        OnPropertyChanged(nameof(PinToolTip));
        OnPropertyChanged(nameof(StartWithWorkspace));
        OnPropertyChanged(nameof(RestoreSession));
        OnPropertyChanged(nameof(RestoreLayout));
    }
}
