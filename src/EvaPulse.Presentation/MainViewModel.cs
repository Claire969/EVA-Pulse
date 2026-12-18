using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using EvaPulse.Core.AccessPoints;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Configuration;
using EvaPulse.Core.Diagnostics;
using EvaPulse.Core.Events;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Pulse;
using EvaPulse.Core.Settings;
using EvaPulse.Presentation.Chart;
using EvaPulse.Presentation.Interfaces;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Modules;
using EvaPulse.Presentation.Probes;
using EvaPulse.Presentation.Pulsator;
using EvaPulse.Presentation.Themes;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation;

/// <summary>Everything the main window needs, created by the application's composition root.</summary>
public sealed record AppServices
{
    public required INetworkAdapterService Adapters { get; init; }

    /// <summary>Advanced list including non-IP pseudo-interfaces.</summary>
    public required Func<IReadOnlyList<NetworkAdapterInfo>> AllAdapters { get; init; }

    public required IAdapterNetworkStateSource Network { get; init; }

    public required IWirelessInformationService Wifi { get; init; }

    public required IPublicIpService PublicIp { get; init; }

    public required IReadOnlyList<IProbe> Probes { get; init; }

    public IPowerEventSource? Power { get; init; }

    public required SettingsService Settings { get; init; }

    public required IMonotonicClock Clock { get; init; }

    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Asks the user a yes/no question (e.g. overwrite a protected settings file). Default: no.</summary>
    public Func<string, bool> Confirm { get; init; } = _ => false;

    /// <summary>Local manufacturer database for access point names (may be replaced later with <see cref="MainViewModel.UseVendors"/>).</summary>
    public MacVendorDatabase Vendors { get; init; } = MacVendorDatabase.Empty;

    /// <summary>Plays the optional AP-change sound (off by default in the module).</summary>
    public Action? PlayApChangeSound { get; init; }

    /// <summary>
    /// Manufacturer database on disk, with first-run download on request. Null: none (the database stays as
    /// given by <see cref="Vendors"/>; nothing is offered).
    /// </summary>
    public IMacVendorStore? VendorStore { get; init; }

    /// <summary>Phase 6.2: full IPv4 snapshot reader (non-elevated). Null: the IP module shows what NetworkInterface reports only.</summary>
    public IIpv4ConfigurationReader? Ipv4Reader { get; init; }

    /// <summary>Phase 6.2: IPv4 writer through the elevated helper (UAC). Null: editing is not offered.</summary>
    public IIpv4ConfigurationWriter? Ipv4Writer { get; init; }

    /// <summary>Phase 6.2: best-effort on-link address check for the editor, or null.</summary>
    public IAddressConflictProbe? AddressProbe { get; init; }

    /// <summary>r5.4.4: TCP connect check of the Configuration Overlay (explicit Check only), or null.</summary>
    public ITcpReachabilityProbe? TcpProbe { get; init; }

    /// <summary>Phase 6.2 rev. 2: DHCP renew / release (unelevated first, helper on "access denied"), or null.</summary>
    public IDhcpLeaseControl? Dhcp { get; init; }

    /// <summary>Phase 6.2 rev. 2: Windows DNS cache flush (machine-wide), or null.</summary>
    public IDnsCacheFlusher? DnsFlusher { get; init; }

    /// <summary>Phase 6.2 rev. 2: ICMP probe for the IP instances' Play / Stop and the pre-write check (source-bound), or null.</summary>
    public IProbe? InstanceIcmp { get; init; }

    /// <summary>Phase 6.2 rev. 2: Windows network change notifications for fast refresh, or null (polling only).</summary>
    public INetworkChangeNotifier? NetworkNotifier { get; init; }

    /// <summary>
    /// Development only (Kura, 2026-12-08): the Ship Update script next to EvaPulse.exe (Update-EvaPulse.ps1), or null. The
    /// Dock button exists only when it is there; it is not part of a published build.
    /// </summary>
    public string? ShipUpdateScript { get; init; }

    /// <summary>r5.3: theme import / export dialogs (null: import and export unavailable).</summary>
    public EvaPulse.Presentation.Themes.IThemeFiles? ThemeFiles { get; init; }

    /// <summary>Phase 6.4: route verification for Pulse Core (null: routes reported as not checked).</summary>
    public IRouteVerifier? Routes { get; init; }

    /// <summary>6.5-m2: TTL-limited ICMP echo for the Pulsator's bounded upstream discovery, or null.</summary>
    public IHopProbe? HopProbe { get; init; }

    /// <summary>6.5-m2: host-name resolution through an interface's own DNS server, or null.</summary>
    public IHostResolver? HostResolver { get; init; }

    /// <summary>6.5-m4: the shared recording store (explicit Record only; no database before the first Record). Null: unavailable.</summary>
    public EvaPulse.Core.Recording.IRecordingStore? Recording { get; init; }

    /// <summary>6.5-m5: read-only access to the recordings (Session Manager). Null: unavailable.</summary>
    public EvaPulse.Core.Recording.IRecordingArchive? RecordingArchive { get; init; }
}

/// <summary>
/// Main window view model (sections A–H). Updated by <see cref="Tick"/> on the UI thread about 10 times per
/// second; all network or Windows calls run in the background and their results are applied on the next tick,
/// so the UI thread never blocks and never receives updates from another thread.
/// </summary>
public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly EventHandler<PowerEvent>? _powerForward;
    private readonly IPowerEventSource? _power;

    public static readonly IReadOnlyList<TimeSpan> HistoryOptions =
        [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)];

    private static readonly TimeSpan IpRefresh = TimeSpan.FromSeconds(10);

    private readonly AppServices _services;
    private readonly MonitoringEngine _engine;
    private readonly EventLogService _log;
    private DiagnosticEngine _diagnostics;
    private MonitoringSettings _settings;

    // Background results, written by worker tasks, applied by Tick on the UI thread.
    // Published with plain reference writes and taken with Interlocked.Exchange (full fence).
    private WifiInfo? _pendingWifi;
    private IpConfiguration? _pendingIp;
    private IReadOnlyList<NetworkAdapterInfo>? _pendingAdapters;
    private readonly InterfaceSelection _classicInterfaces;
    private readonly WifiReadChannel _apWifiRead;
    private PublicIpResult? _pendingPublicIp;
    private readonly IpProfileBook _profiles;
    private readonly IpInstanceServices _ipServices;
    private int _networkDirty = 1;
    private int _wifiBusy;
    private int _ipBusy;
    private int _publicIpBusy;
    // null = never refreshed (TimeSpan.MinValue would overflow in "now - last").
    private TimeSpan? _lastWifiRefresh;
    private TimeSpan? _lastWifiSuccess;
    private DateTimeOffset? _lastWifiSuccessUtc;
    private int _wifiReadFailed;
    private bool _wifiError;
    private TimeSpan? _lastIpRefresh;
    private long _logVersion = -1;
    private bool _suppressAdapterChange;
    private bool _disposed;
    private bool _showClassicDashboard;
    private DesktopLayout _desktop = DesktopLayout.Default;
    private bool _protectedSectionDeclined;
    private readonly AccessPointDirectory _directory;

    private NetworkAdapterInfo? _adapter;
    private IpConfiguration? _ip;
    private WifiInfo? _wifi;
    private PublicIpResult? _publicIpResult;
    private string? _savedAdapterMissing;

    private bool _isRunning;
    private bool _showAllAdapters;
    private IReadOnlyList<AdapterItem> _adapterChoices = [];
    private AdapterItem? _selectedAdapter;
    private string? _adapterNotice;
    private string _connectionText = "Stopped";
    private StatusKind _connectionKind = StatusKind.Neutral;
    private string _sessionDuration = Format.None;
    private ProbePanelState? _gateway;
    private ProbePanelState? _internet;
    private ProbePanelState? _dns;
    private DiagnosticBanner _banner;
    private IReadOnlyList<DetailRow> _ipRows = [];
    private IReadOnlyList<DetailRow> _wifiRows = [];
    private bool _isWifi;
    private TimeSpan _chartHistory;
    private TimeSpan _chartNow;
    private bool _showGateway = true;
    private bool _showInternet = true;
    private bool _showDns = true;
    private TrayState _trayState = TrayState.Stopped;
    private string _quickView = "EVA Pulse — Monitoring stopped";

    public MainViewModel(AppServices services, SettingsLoadResult loaded, AdapterSelection initialSelection)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(loaded);
        ArgumentNullException.ThrowIfNull(initialSelection);

        _services = services;
        _settings = loaded.Settings;
        _chartHistory = _settings.ChartHistory;
        _log = new EventLogService(services.Clock);
        _diagnostics = new DiagnosticEngine(DiagnosticOptions.From(_settings));
        // Phase 6.4: one application-scoped Pulse Core for every recurring probe. Classic monitoring and the IP instances
        // use the same ICMP transport (when one is provided), so equivalent requests share one stream.
        Pulse = new PulseCore(new TimeProviderMonotonicClock(services.Time), services.Time, routes: services.Routes);
        if (services.Power is { } power)
        {
            // 6.5-m2: the real suspend / resume signal reaches Pulse Core (every consumer: Pulsator, IP instances, Classic):
            // nothing is sent while asleep, contexts renew on resume, no catch-up burst, no artificial failure.
            _powerForward = (_, e) =>
            {
                if (e == PowerEvent.Suspending)
                {
                    Pulse.NotifySystemSuspending();
                }
                else
                {
                    Pulse.NotifySystemResumed();
                }
            };
            power.PowerChanged += _powerForward;
            _power = power;
        }
        var transports = services.Probes.ToDictionary(p => p.Kind);
        if (services.InstanceIcmp is { } sharedIcmp)
        {
            transports[ProbeKind.Gateway] = sharedIcmp;
            transports[ProbeKind.Internet] = sharedIcmp;
        }

        _engine = new MonitoringEngine(Pulse, transports, services.Network, services.Power);
        _engine.EventRaised += (_, e) => _log.Record(e);
        services.Network.StateChanged += OnNetworkChanged;

        _log.RecordApplicationStarted();
        foreach (var message in loaded.Messages)
        {
            Notices.Add(message);
            _log.Add(Severity.Warning, EventCategory.Settings, message);
        }

        _adapter = initialSelection.Adapter;
        if (initialSelection.Status == AdapterSelectionStatus.SavedAdapterMissing)
        {
            _savedAdapterMissing = _settings.SelectedAdapterName ?? _settings.SelectedAdapterId;
            _log.Add(Severity.Warning, EventCategory.Network, initialSelection.Message);
        }

        _adapterNotice = initialSelection.Status is AdapterSelectionStatus.SavedAdapterMissing or AdapterSelectionStatus.NoAdapter
            ? initialSelection.Message
            : null;

        _banner = DiagnosticBanner.From(_diagnostics.Evaluate(_engine.GetSnapshot()));
        _isWifi = _adapter?.Kind == AdapterKind.WiFi;

        // ----- Phase 6.1: workspace and Access Point module (sections independent of monitoring settings) -----
        var sectionWarnings = new List<string>();
        var layout = WorkspaceLayout.FromJson(services.Settings.ReadSection(WorkspaceSection), sectionWarnings);
        _directory = AccessPointDirectory.FromJson(services.Settings.ReadSection(AccessPointsSection), services.Vendors, sectionWarnings);

        // Phase 6.2.2 start-up policy. Fresh start: Pulse Dock only (no Workspace, no instrument, no extra probe).
        // Settings from before 6.2.2 (workspace saved, no desktop section): previous behaviour kept (Workspace shown,
        // what was open reopens). "Restore saved layout" off: default placement; "Restore previous session" off: every
        // instrument starts closed, its placement remembered for an explicit opening.
        var desktopNode = services.Settings.ReadSection(DesktopSection);
        _desktop = desktopNode is null && services.Settings.ReadSection(WorkspaceSection) is not null
            ? DesktopLayout.ForExistingUser
            : DesktopLayout.FromJson(desktopNode, sectionWarnings);
        // Phase 6.3.2-a1: a 6.3.2 file has two presentation memories (Workspace + compact): merged once into one
        // presentation per widget (backup first), before the start-up policy is applied as for any layout.
        if (PresentationMigration.IsNeeded(_desktop))
        {
            (layout, _desktop) = PresentationMigration.Migrate(layout, _desktop);
            MigratePresentation(services, layout, _desktop, sectionWarnings);
        }

        layout = StartupLayout(layout, _desktop);
        _desktop = _desktop with { WorkspaceVisible = _desktop.WorkspaceAtStart };
        _desktop = _desktop with { LauncherVisible = _desktop.LauncherVisible || _desktop.WorkspaceVisible }; // one shell
        foreach (var warning in sectionWarnings)
        {
            Notices.Add(warning);
            _log.Add(Severity.Warning, EventCategory.Settings, warning);
        }

        AccessPoint = new AccessPointModuleViewModel(_directory, layout, services.Time);
        AccessPoint.DirectoryChanged += (_, _) => SaveDirectory();
        AccessPoint.ApChanged += OnApChanged;
        AccessPoint.Update(null, false); // r5.2.1: its own Wi-Fi source is bound once interfaces are read

        // ----- Phase 6.1 final: first-run manufacturer database (loaded in the background, download only on request) -----
        VendorData = new VendorDataViewModel(services.VendorStore, UseVendors);
        VendorData.StatusChanged += (_, message) =>
        {
            if (VendorData.State == VendorDataState.Failed)
            {
                _log.Add(Severity.Warning, EventCategory.Application, message);
            }
        };
        AccessPoint.VendorDatabaseRequested += (_, _) => VendorData.ShowCommand.Execute(null);

        // ----- Phase 6.2: Module 02 — IP Configuration -----
        var profileWarnings = new List<string>();
        _profiles = IpProfileBook.FromJson(services.Settings.ReadSection(IpProfilesSection), profileWarnings);
        foreach (var warning in profileWarnings)
        {
            Notices.Add(warning);
            _log.Add(Severity.Warning, EventCategory.Settings, warning);
        }

        // 6.5-r3: the module types of this build (registered once, here; no plug-in loading).
        Modules = CreateRegistry();

        // 6.5-r2: one passive interface context shared by every module instance (each keeps its own selection).
        Interfaces = new InterfaceContext(services.Adapters.GetAdapters, services.AllAdapters, services.Clock, notifier: services.NetworkNotifier);
        // r5.1 (BUG-04): the Classic selector has its own selection on the shared context, so its list follows adapters
        // plugged or removed without a Windows address notification (before: re-read only on such a notification).
        _classicInterfaces = Interfaces.CreateSelection(_adapter?.Id);
        RefreshAdaptersCommand = new RelayCommand(() => ApplyAdapters(_classicInterfaces.Refresh()));

        // r5.2.1: the Access Point reads its own Wi-Fi source (Auto or an explicit adapter), not the Classic adapter.
        _apWifiRead = new WifiReadChannel(services.Wifi.GetWifiInfo);
        AccessPoint.SourceChanged += (_, _) => _apWifiRead.Bind(AccessPoint.SourceId);
        AccessPoint.RefreshSourcesRequested += (_, _) => ApplyAdapters(_classicInterfaces.Refresh());
        AccessPoint.ApplyAdapters(Interfaces.Current.Adapters);
        _ipServices = new IpInstanceServices
        {
            Interfaces = Interfaces,
            Adapters = services.Adapters.GetAdapters,
            AllInterfaces = services.AllAdapters,
            Gate = new AdapterOperationGate(),
            Book = _profiles,
            SaveBook = SaveProfiles,
            Clock = services.Clock,
            Time = services.Time,
            Reader = services.Ipv4Reader,
            Writer = services.Ipv4Writer,
            Dhcp = services.Dhcp,
            DnsFlush = services.DnsFlusher is { } flusher ? new DnsFlushCoordinator(flusher, services.Time) : null,
            Icmp = services.InstanceIcmp,
            Pulse = Pulse,
            Conflicts = new AddressConflictChecker(services.InstanceIcmp, services.AddressProbe, OtherLocalAddresses),
            Arp = services.AddressProbe,
            Availability = new AddressAvailabilityChecker(services.InstanceIcmp, services.AddressProbe, services.TcpProbe, OtherLocalAddresses),
            Notifier = services.NetworkNotifier,
            Confirm = services.Confirm,
            Log = (severity, category, message) => _log.Add(severity, category, message),
            CanUseAdapter = CanUseAdapter,
            AroundReconfiguration = AroundReconfigurationAsync,
        };
        if (layout.AccessPointMode is null)
        {
            // r5.2: a workspace saved before modes keeps the Access Point's full (Advanced) view; a fresh one starts Simple.
            layout = layout with
            {
                AccessPointMode = services.Settings.ReadSection(WorkspaceSection) is not null ? ModulePresentationMode.Advanced : ModulePresentationMode.Simple,
            };
        }

        Workspace = new WorkspaceViewModel(layout, AccessPoint, ipModules: true);
        Workspace.Confirm = services.Confirm; // Phase 6.3: Reset layout asks first
        Workspace.LayoutChanged += (_, l) => SaveSection(WorkspaceSection, l.ToJson());
        Workspace.AddIpRequested += (_, zone) => AddIpInstance(null, zone);
        Workspace.IpCloseRequested += (_, id) => CloseIpInstance(id);
        foreach (var entry in layout.IpInstances)
        {
            CreateIpInstance(entry, save: false);
        }

        // Phase 6.2.2: no instrument is created at a fresh start any more (Pulse Dock opens them on demand).

        UpdateIpTile();

        // ----- Phase 6.2.2: module host, Pulse Dock, Workspace vs desktop-only use -----
        AccessPoint.SetMode(IsCompactMode); // Phase 6.3.2-a1: the shell mode only; the presentation is the layout's
        WireModule(AccessPoint);

        Workspace.ModulesChanged += (_, _) => RaiseModulesChanged();
        IpInstances.CollectionChanged += (_, _) => RaiseModulesChanged();
        // ----- Phase 6.4.1: Probe Launcher / Probe Manager (read side of Pulse Core; hidden at every launch) -----
        ProbeMonitor = new ProbeMonitorViewModel(Pulse, services.Confirm);
        ProbeLauncher = new ProbeLauncherViewModel(ProbeMonitor);
        // 6.5-r2: the common window contract; the Launcher is still closed (hidden) at every launch.
        // 6.5-r3: its placement (zone, docked or window, bounds, pin) is the Workspace's hosted entry; a 6.5-r2 file has
        // none yet: the probeLauncher section's window memory is migrated into it at the first opening.
        var probeLauncherNode = services.Settings.ReadSection(ProbeLauncherSection) as JsonObject;
        ModuleState = new ModuleStateStore(
            services.Settings.ReadSection,
            (name, node) => SaveSection(name, node),
            label => services.Settings.SaveBackupCopy(label),
            (severity, category, message) => _log.Add(severity, category, message));
        ModuleState.CheckVersions(probeLauncherNode, services.Settings.ReadSection(PulsatorsSection), services.Settings.ReadSection(ModuleCoordinator.StateSection));
        var launcherPlacement = Workspace.HostedPlacement(ProbeLauncherViewModel.ModuleId);
        var launcherState = launcherPlacement?.Window ?? ModuleWindowState.ReadFrom(probeLauncherNode, ModuleWindowState.Window, out _);
        if (launcherPlacement is not null || probeLauncherNode is not null)
        {
            launcherState = launcherState.SavedBeforeModes(); // r5.2: an existing Launcher keeps its full view
        }

        ProbeLauncher.ApplyWindowState(launcherState with { Hidden = true });
        ProbeLauncher.Zone = launcherPlacement?.Zone ?? Modules.Get(ProbeLauncherViewModel.ModuleId).DefaultZone;
        if (launcherPlacement is { Open: true })
        {
            Workspace.CloseHosted(ProbeLauncherViewModel.ModuleId, forget: false); // closed at every launch, placement kept
        }

        ProbeLauncher.SetMode(IsCompactMode);
        ProbeLauncher.HideRequested += (_, _) => CloseProbeLauncher();
        ProbeLauncher.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(HostedModule.IsPinned))
            {
                SaveProbeLauncherWindow();
            }
        };
        WireModule(ProbeLauncher);
        ToggleProbeLauncherCommand = new RelayCommand(ToggleProbeLauncher);
        OpenProbeManagerCommand = ProbeMonitor.OpenManagerCommand;
        RecordingArchive = services.RecordingArchive;
        RecordingMaintenance = services.Recording as EvaPulse.Core.Recording.IRecordingMaintenance;
        OpenSessionManagerCommand = new RelayCommand(() => SessionManagerRequested?.Invoke(this, EventArgs.Empty),
            () => RecordingArchive is not null && RecordingMaintenance is not null);
        ToggleAllMonitoringCommand = ProbeMonitor.TogglePauseAllCommand;

        // ----- Phase 6.5: Pulsator instances (restored stopped; monitoring never resumes by itself) -----
        _pulsatorServices = new PulsatorServices
        {
            Pulse = Pulse,
            Interfaces = Interfaces,
            Adapters = services.Adapters.GetAdapters,
            Reader = services.Ipv4Reader,
            Icmp = services.InstanceIcmp ?? services.Probes.FirstOrDefault(p => p.Kind == ProbeKind.Internet),
            Dns = services.Probes.FirstOrDefault(p => p.Kind == ProbeKind.Dns),
            Confirm = services.Confirm,
            Routes = services.Routes, // m2: Windows' gateway choice and the discovery constraint (read-only)
            Hops = services.HopProbe,
            Resolver = services.HostResolver,
            Wireless = services.Wifi, // m3.1: passive WLAN attributes for Wi-Fi events (read with the interface read)
            Recording = services.Recording, // m4: one shared writer for every Pulsator
            OpenSessions = () => SessionManagerRequested?.Invoke(this, EventArgs.Empty), // m5
        };
        if (services.Settings.ReadSection(PulsatorsSection) is JsonArray savedPulsators)
        {
            foreach (var node in savedPulsators)
            {
                if (PulsatorViewModel.FromJson(node, _pulsatorServices) is { } restored)
                {
                    AttachPulsator(restored, save: false);
                }
            }
        }

        ToggleThemeGalleryCommand = new RelayCommand(ToggleThemeGallery);
        ShipUpdateCommand = new RelayCommand(ShipUpdate, () => CanShipUpdate);
        ToggleGlobalModeCommand = new RelayCommand(ToggleGlobalMode, () => GlobalMode != GlobalModeState.None);
        SetAllSimpleCommand = new RelayCommand(() => SetAllModes(ModulePresentationMode.Simple), () => GlobalMode != GlobalModeState.None);
        SetAllAdvancedCommand = new RelayCommand(() => SetAllModes(ModulePresentationMode.Advanced), () => GlobalMode != GlobalModeState.None);
        PulsatorTileCommand = new RelayCommand(TogglePulsators);
        AddPulsatorCommand = new RelayCommand(() => AddPulsator(null));

        // ----- r5.3: one theme service (selection and personal themes in the "themes" section); applied by the App -----
        Themes = new ThemeService(() => services.Settings.ReadSection(ThemeService.Section), node => SaveSection(ThemeService.Section, node));
        foreach (var warning in Themes.Warnings)
        {
            Notices.Add(warning);
            _log.Add(Severity.Warning, EventCategory.Settings, warning);
        }

        // ----- 6.5-r4: modules of the generic path (registry factory): opened, restored and closed by the coordinator -----
        ModuleKit = new ModuleCoordinator(
            Modules,
            Workspace,
            new ModuleServices
            {
                Interfaces = Interfaces,
                Clock = services.Clock,
                Log = (severity, category, message) => _log.Add(severity, category, message),
                Confirm = services.Confirm,
                Themes = Themes,
                ThemeFiles = services.ThemeFiles,
            },
            ModuleState,
            () => IsCompactMode,
            ActivateModule,
            WireModule,
            RaiseModulesChanged);
        ModuleKit.RestoreAtLaunch();

        // r5.4: "Edit in Space Shipyard" (Gallery) opens the editor on that theme; a Workspace test shows in the Dock.
        Themes.EditRequested += (_, id) =>
        {
            if (ModuleKit.Open(ThemeEditorViewModel.ModuleTypeId) is ThemeEditorViewModel editor)
            {
                editor.Edit(id);
            }
        };
        Themes.PreviewChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsThemeTestRunning));
            OnPropertyChanged(nameof(ThemeTestText));
            StopThemeTestCommand.RaiseCanExecuteChanged();
        };
        StopThemeTestCommand = new RelayCommand(() => Themes.EndPreview(), () => Themes.IsPreviewing);

        Launcher = new LauncherViewModel(this);
        Launcher.Sync();
        ShowWorkspaceCommand = new RelayCommand(() => IsWorkspaceVisible = true);
        ShowLauncherCommand = new RelayCommand(ShowPulseDock);

        StartCommand = new AsyncRelayCommand(StartAsync, () => !IsRunning && _adapter is not null);
        StopCommand = new AsyncRelayCommand(StopAsync, () => IsRunning);
        OpenSettingsCommand = new RelayCommand(() => SettingsRequested?.Invoke(this, EventArgs.Empty));
        RefreshPublicIpCommand = new RelayCommand(() => RequestPublicIp(force: true), () => _settings.PublicIpLookupEnabled);
    }

    public const string WorkspaceSection = "workspace";

    /// <summary>6.5-r3: module types of this build (descriptors: ids, names, icons, instancing, capabilities).</summary>
    public ModuleRegistry Modules { get; }

    /// <summary>6.5-r4: module and window orchestration of the generic path (registry factories).</summary>
    public ModuleCoordinator ModuleKit { get; }

    /// <summary>6.5-r4: module-owned settings sections (Pulsators, Probe Launcher, generic module state), newer-state safe.</summary>
    public ModuleStateStore ModuleState { get; }

    /// <summary>
    /// 6.5-r3: the built-in module types, in tile and stack order. A new module type is one more descriptor here, its view
    /// model (a <see cref="HostedModule"/>) and one view template in the application; the Dock and Workspace operations
    /// need no change.
    /// </summary>
    public static ModuleRegistry CreateRegistry()
    {
        var registry = new ModuleRegistry();
        registry.Register(new ModuleDescriptor
        {
            TypeId = WorkspaceLayout.AccessPointModuleId, DisplayName = "WiFi Comms", IconKey = "Wifi",
            Instancing = ModuleInstancing.Single, Capabilities = ModuleCapabilities.Dock, DefaultZone = DockZone.Left,
            DefaultWindow = ModuleWindowState.Docked, InLauncherCatalogue = true,
            Summary = "Wi-Fi / access point: signal (dBm and quality), band and channel, names, roaming history.",
        });
        registry.Register(new ModuleDescriptor
        {
            TypeId = WorkspaceLayout.IpConfigurationModuleId, DisplayName = "IP Navigator", IconKey = "Crosshair", InstancePrefix = "ip",
            Instancing = ModuleInstancing.Multiple, DefaultWindow = ModuleWindowState.Docked, InLauncherCatalogue = true,
            Summary = "One network interface: address, subnet, gateway and DNS; reviewed static / DHCP changes, ping, profiles.",
            Capabilities = ModuleCapabilities.Dock | ModuleCapabilities.InterfaceSelection | ModuleCapabilities.PulseConsumer,
        });
        registry.Register(new ModuleDescriptor
        {
            TypeId = ProbeLauncherViewModel.ModuleId, DisplayName = "Probe Launcher", IconKey = "Satellite",
            Instancing = ModuleInstancing.Single, Capabilities = ModuleCapabilities.Dock | ModuleCapabilities.ClosedAtLaunch,
            Summary = "Pulse Core supervision: active streams, consumers and the dispatch constellation.",
        });
        registry.Register(new ModuleDescriptor
        {
            TypeId = "pulsator", DisplayName = "Pulsator", IconKey = "Heartbeat",
            Instancing = ModuleInstancing.Multiple,
            Capabilities = ModuleCapabilities.Dock | ModuleCapabilities.InterfaceSelection | ModuleCapabilities.PulseConsumer,
            Summary = "Heartbeat of one interface: gateway, upstream and Internet probes with a live chart.",
        });
        registry.Register(ModuleKitSampleViewModel.Descriptor); // 6.5-r4: the Module Kit example (generic path)
        registry.Register(ThemeGalleryViewModel.Descriptor); // r5.3: Theme Gallery (generic path, single)
        registry.Register(ThemeEditorViewModel.Descriptor); // r5.4: Space Shipyard theme editor (generic path, single)
        return registry;
    }

    /// <summary>
    /// 6.5-r2: shared passive interface context of the modules (adapter lists read once for every instance, bounded
    /// rate). There is no global module selection: each instance owns an <see cref="InterfaceSelection"/>. The Classic
    /// monitoring selection is separate and unchanged.
    /// </summary>
    public InterfaceContext Interfaces { get; }

    /// <summary>Phase 6.4.1: Probe Launcher window memory (bounds, pin). Never its open state: hidden at every launch.</summary>
    public const string ProbeLauncherSection = "probeLauncher";

    /// <summary>Phase 6.5: open Pulsator instances (interface, probe settings, window memory). Never a running state.</summary>
    public const string PulsatorsSection = "pulsators";

    private readonly PulsatorServices _pulsatorServices;

    /// <summary>Phase 6.5: open Pulsator instances (several: one per interface of interest).</summary>
    public ObservableCollection<PulsatorViewModel> Pulsators { get; } = [];

    /// <summary>Dock Pulsator tile: none open → a new Pulsator on the default interface; else show / hide them all.</summary>
    public RelayCommand PulsatorTileCommand { get; }

    /// <summary>Dock Pulsator tile menu: a new Pulsator (next interface without one, else the default).</summary>
    public RelayCommand AddPulsatorCommand { get; }

    /// <summary>Any Pulsator is monitoring (Dock tile mark).</summary>
    public bool IsAnyPulsatorRunning => Pulsators.Any(p => p.RunState == PulsatorRunState.Running);

    public string PulsatorToolTip => Pulsators.Count == 0
        ? "Pulsator — heartbeat of an interface (gateway, upstream, Internet). Click to open one."
        : $"Pulsator — {Pulsators.Count} open, {Pulsators.Count(p => p.RunState == PulsatorRunState.Running)} monitoring. Click: show / hide all · Right-click: new Pulsator";

    /// <summary>Opens a new Pulsator (stopped) and shows it. Opening never starts monitoring.</summary>
    public PulsatorViewModel AddPulsator(string? adapterId)
    {
        var adapters = _services.Adapters.GetAdapters();
        adapterId ??= adapters.Where(a => a.IsUp).FirstOrDefault(a => Pulsators.All(p => !string.Equals(p.AdapterId, a.Id, StringComparison.OrdinalIgnoreCase)))?.Id
                      ?? AdapterFilter.DefaultChoice(adapters)?.Id ?? adapters.FirstOrDefault()?.Id;
        var pulsator = new PulsatorViewModel(Guid.NewGuid(), adapterId, _pulsatorServices);
        pulsator.LoadPresentation(floating: true, recalled: false, hidden: false, minimized: false);
        AttachPulsator(pulsator, save: true);
        SavePulsators();
        RaiseModulesChanged();
        pulsator.RequestWindowActivation();
        return pulsator;
    }

    private void AttachPulsator(PulsatorViewModel pulsator, bool save)
    {
        // 6.5-r3: hosted through the common path. Its Workspace entry (zone, docked or window) wins; a 6.5-r2 Pulsator has
        // none yet and keeps the window state read from its own section (migrated, nothing lost).
        var entry = Workspace.HostedPlacement(pulsator.Id) is { } saved
            ? saved with { Window = saved.Window.SavedBeforeModes() } // r5.2: saved before modes → its full view
            : new HostedModuleLayout(pulsator.TypeId, pulsator.Id, Modules.Get(pulsator.TypeId).DefaultZone, true, pulsator.WindowState);
        pulsator.ApplyWindowState(entry.Window);
        pulsator.Zone = entry.Zone;
        pulsator.SetMode(IsCompactMode);
        pulsator.ConfigChanged += (_, _) => SavePulsators();
        pulsator.HideRequested += (_, _) => ClosePulsator(pulsator);
        pulsator.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(PulsatorViewModel.RunState))
            {
                OnPropertyChanged(nameof(IsAnyPulsatorRunning));
                OnPropertyChanged(nameof(PulsatorToolTip));
            }
            else if (e.PropertyName is nameof(HostedModule.IsPinned) or HostedModule.PresentationProperty)
            {
                SavePulsators();
            }
        };
        WireModule(pulsator);
        Pulsators.Add(pulsator);
        Workspace.OpenHosted(pulsator, entry, save);
        OnPropertyChanged(nameof(PulsatorToolTip));
    }

    private void ClosePulsator(PulsatorViewModel pulsator)
    {
        pulsator.Dispose(); // its leases are released (shared streams continue for other consumers)
        Pulsators.Remove(pulsator);
        Workspace.CloseHosted(pulsator.Id, forget: true); // a closed Pulsator is discarded with its settings
        SavePulsators();
        RaiseModulesChanged();
        OnPropertyChanged(nameof(IsAnyPulsatorRunning));
        OnPropertyChanged(nameof(PulsatorToolTip));
    }

    /// <summary>Family toggle (as the IP tile): none open → new; any visibly presented → hide all; else show all.</summary>
    public void TogglePulsators()
    {
        if (Pulsators.Count == 0)
        {
            AddPulsator(null);
            return;
        }

        if (Pulsators.Any(p => p.IsVisiblyPresented))
        {
            foreach (var p in Pulsators)
            {
                p.Hide();
            }
        }
        else
        {
            foreach (var p in Pulsators)
            {
                p.Show(activate: false);
            }

            Pulsators[^1].RequestWindowActivation();
        }

        SavePulsators();
    }

    private void SavePulsators()
    {
        ModuleState.Save(PulsatorsSection, new JsonArray(Pulsators.Select(p => (JsonNode)p.ToJson()).ToArray()));
    }

    /// <summary>Phase 6.4.1: Pulse Core read model shared by the Probe Launcher, the Probe Manager and the Dock icon.</summary>
    public ProbeMonitorViewModel ProbeMonitor { get; }

    /// <summary>Phase 6.4.1: the optional compact supervision widget (one instance).</summary>
    public ProbeLauncherViewModel ProbeLauncher { get; }

    /// <summary>Dock satellite icon, left click: show / hide the Probe Launcher (never expands the shell).</summary>
    public RelayCommand ToggleProbeLauncherCommand { get; }

    /// <summary>Dock satellite icon menu: the Probe Manager window.</summary>
    public RelayCommand OpenProbeManagerCommand { get; }

    /// <summary>6.5-m5: opens the Session Manager (offline; never starts a probe, monitoring or a recording).</summary>
    public RelayCommand OpenSessionManagerCommand { get; }

    public event EventHandler? SessionManagerRequested;

    public EvaPulse.Core.Recording.IRecordingArchive? RecordingArchive { get; }

    public EvaPulse.Core.Recording.IRecordingMaintenance? RecordingMaintenance { get; }

    /// <summary>Dock satellite icon menu: Pause all / Resume all recurring monitoring.</summary>
    public RelayCommand ToggleAllMonitoringCommand { get; }

    private bool _probeLauncherOpen;

    /// <summary>The Probe Launcher is open (shown, minimised or hidden): it is one of the open modules.</summary>
    public bool IsProbeLauncherOpen => _probeLauncherOpen;

    /// <summary>
    /// Left click on the Dock icon: closed or not visibly presented → shown in its window; shown → hidden. Presentation
    /// only (Pulse Core and its subscriptions are untouched).
    /// </summary>
    public void ToggleProbeLauncher()
    {
        if (_probeLauncherOpen && ProbeLauncher.IsVisiblyPresented)
        {
            ProbeLauncher.Hide();
            return;
        }

        if (!_probeLauncherOpen)
        {
            // 6.5-r3: opened through the common hosting path, where its placement says (zone or window).
            _probeLauncherOpen = true;
            var entry = Workspace.HostedPlacement(ProbeLauncher.Id)
                        ?? new HostedModuleLayout(ProbeLauncher.TypeId, ProbeLauncher.Id, ProbeLauncher.Zone, true, ProbeLauncher.WindowState);
            Workspace.OpenHosted(ProbeLauncher, entry with { Window = entry.Window.Reopened() }, save: true);
        }

        ActivateModule(ProbeLauncher); // shown where its placement says; never expands the shell
        RaiseModulesChanged();
    }

    // ----- r5.3: Theme Gallery and global Simple / Advanced ------------------------------------------------------

    // ----- Development: Ship Update (Dock button, only when the script is next to EvaPulse.exe) ---------------------

    /// <summary>The Ship Update script is present: the Dock shows its button.</summary>
    public bool CanShipUpdate => _services.ShipUpdateScript is not null;

    /// <summary>Asks, then lets the application start the script and quit; the script reopens EVA Pulse (updated or not).</summary>
    public RelayCommand ShipUpdateCommand { get; }

    /// <summary>Confirmed: start the Ship Update script, then quit (the App does both; settings are kept).</summary>
    public event EventHandler? ShipUpdateRequested;

    private void ShipUpdate()
    {
        if (!CanShipUpdate)
        {
            return;
        }

        if (QuitBlocker() is { } blocker)
        {
            Notices.Add("Ship Update postponed: " + blocker);
            return;
        }

        if (_services.Confirm("Ship Update (development)\n\nEVA Pulse will close, look for a newer green build on GitHub in a console window, " +
            "and reopen afterwards, updated or not. Settings, profiles and the layout are kept.\n\nContinue?"))
        {
            ShipUpdateRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>r5.3: the application's theme service (selection, collections, import / export).</summary>
    public ThemeService Themes { get; }

    /// <summary>r5.4: a Space Shipyard draft is being tested on the Workspace (temporary; the Dock offers Stop).</summary>
    public bool IsThemeTestRunning => Themes.IsPreviewing;

    public string ThemeTestText => Themes.Preview is { } p
        ? $"Testing theme \"{p.Name}\" (not saved). Click to stop the test and show {Themes.Active.Name} again."
        : string.Empty;

    /// <summary>r5.4: ends the Workspace test from anywhere (the editor may be hidden).</summary>
    public RelayCommand StopThemeTestCommand { get; private set; } = null!;

    /// <summary>Dock palette button: opens the Theme Gallery, or hides it when it is visibly shown.</summary>
    public RelayCommand ToggleThemeGalleryCommand { get; }

    private HostedModule? ThemeGallery => ModuleKit.OpenModules.FirstOrDefault(m => m.TypeId == ThemeGalleryViewModel.ModuleTypeId);

    /// <summary>The Theme Gallery is shown (Dock icon in the accent colour).</summary>
    public bool IsThemeGalleryVisible => ThemeGallery is { IsVisiblyPresented: true };

    public void ToggleThemeGallery()
    {
        if (ThemeGallery is { IsVisiblyPresented: true } gallery)
        {
            gallery.Hide();
        }
        else
        {
            ModuleKit.Open(ThemeGalleryViewModel.ModuleTypeId);
        }

        RaiseModulesChanged();
    }

    /// <summary>
    /// Every open module that offers Simple / Advanced (shown, docked, in a window, minimised or hidden): WiFi Comms when
    /// open, IP Navigator instances, Pulsators, the Probe Launcher when open, and generic modules that support modes.
    /// Closed modules are not opened and keep their recorded mode.
    /// </summary>
    public IReadOnlyList<HostedModule> ModeModules
    {
        get
        {
            var list = new List<HostedModule>();
            if (Workspace.IsAccessPointOpen)
            {
                list.Add(AccessPoint);
            }

            list.AddRange(IpInstances);
            list.AddRange(Pulsators);
            if (_probeLauncherOpen)
            {
                list.Add(ProbeLauncher);
            }

            list.AddRange(ModuleKit.OpenModules);
            return list.Where(m => m.SupportsPresentationModes).ToList();
        }
    }

    private GlobalModeState _globalMode = GlobalModeState.None;

    /// <summary>Simple, Advanced, Mixed, or None (no open module offers modes).</summary>
    public GlobalModeState GlobalMode
    {
        get => _globalMode;
        private set
        {
            if (SetProperty(ref _globalMode, value))
            {
                ToggleGlobalModeCommand.RaiseCanExecuteChanged();
                SetAllSimpleCommand.RaiseCanExecuteChanged();
                SetAllAdvancedCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private string _globalModeText = string.Empty;

    /// <summary>The aggregate in words, with the counts and what a click does.</summary>
    public string GlobalModeText
    {
        get
        {
            var modules = ModeModules;
            var simple = modules.Count(m => m.IsSimple);
            var advanced = modules.Count - simple;
            return GlobalMode switch
            {
                GlobalModeState.None => "Simple / Advanced for all modules — no open module offers both views.",
                GlobalModeState.Simple => $"All {simple} modules Simple. Click: all Advanced.",
                GlobalModeState.Advanced => $"All {advanced} modules Advanced. Click: all Simple.",
                _ => $"Mixed: {simple} Simple, {advanced} Advanced. Click: all Simple (right-click to choose).",
            };
        }
    }

    /// <summary>Dock sliders: Simple → all Advanced; Advanced or Mixed → all Simple (documented rule).</summary>
    public RelayCommand ToggleGlobalModeCommand { get; }

    public RelayCommand SetAllSimpleCommand { get; }

    public RelayCommand SetAllAdvancedCommand { get; }

    /// <summary>Sets every open module offering modes (per-instance modes are then saved as usual). Opens nothing, sends nothing.</summary>
    public void SetAllModes(ModulePresentationMode mode)
    {
        foreach (var module in ModeModules)
        {
            module.PresentationMode = mode;
        }

        SyncGlobalMode();
    }

    private void ToggleGlobalMode() =>
        SetAllModes(GlobalMode == GlobalModeState.Simple ? ModulePresentationMode.Advanced : ModulePresentationMode.Simple);

    /// <summary>Recomputes the aggregate (called on every UI tick and after changes; cheap: a few modules).</summary>
    public void SyncGlobalMode()
    {
        var modules = ModeModules;
        GlobalMode = modules.Count == 0 ? GlobalModeState.None
            : modules.All(m => m.IsSimple) ? GlobalModeState.Simple
            : modules.All(m => m.IsAdvanced) ? GlobalModeState.Advanced
            : GlobalModeState.Mixed;
        var text = GlobalModeText;
        if (text != _globalModeText)
        {
            _globalModeText = text;
            OnPropertyChanged(nameof(GlobalModeText));
        }
    }

    /// <summary>Any Pulsator is shown (Dock icon colour: visibility, not monitoring — the dot says monitoring).</summary>
    public bool IsAnyPulsatorVisible => Pulsators.Any(p => p.IsVisiblyPresented);

    /// <summary>The Probe Launcher is shown (Dock icon colour; the engine dot below it says Pulse Core activity).</summary>
    public bool IsProbeLauncherVisible => _probeLauncherOpen && ProbeLauncher.IsVisiblyPresented;

    private (bool Gallery, bool Pulsator, bool Launcher) _dockVisibility;

    private void SyncDockVisibility()
    {
        var now = (IsThemeGalleryVisible, IsAnyPulsatorVisible, IsProbeLauncherVisible);
        if (now != _dockVisibility)
        {
            _dockVisibility = now;
            OnPropertyChanged(nameof(IsThemeGalleryVisible));
            OnPropertyChanged(nameof(IsAnyPulsatorVisible));
            OnPropertyChanged(nameof(IsProbeLauncherVisible));
        }
    }

    private void CloseProbeLauncher()
    {
        if (!_probeLauncherOpen)
        {
            return;
        }

        SaveProbeLauncherWindow();
        _probeLauncherOpen = false;
        ProbeLauncher.Hide(); // the next opening shows it again where it was
        Workspace.CloseHosted(ProbeLauncher.Id, forget: false); // 6.5-r3: placement kept for the next opening
        RaiseModulesChanged();
    }

    /// <summary>
    /// Probe Launcher window memory: the common window contract without its open state (it is closed at every launch),
    /// stamped with the module state version.
    /// </summary>
    private void SaveProbeLauncherWindow()
    {
        var node = (ProbeLauncher.WindowState with { Hidden = false, Minimized = false }).WriteTo(new JsonObject());
        ModuleState.Save(ProbeLauncherSection, ModuleStateVersion.Stamp(node));
    }
    public const string AccessPointsSection = "accessPoints";
    public const string IpProfilesSection = "ipProfiles";

    /// <summary>Phase 6.2.2: Launcher and Workspace visibility (independent of monitoring and of the workspace layout).</summary>
    public const string DesktopSection = "desktop";

    /// <summary>Raised when the user asks for the Settings window; the view shows it.</summary>
    public event EventHandler? SettingsRequested;

    public AsyncRelayCommand StartCommand { get; }

    /// <summary>Phase 6.1 modular workspace (shown by default).</summary>
    public WorkspaceViewModel Workspace { get; }

    /// <summary>Module 01 — Access Point.</summary>
    public AccessPointModuleViewModel AccessPoint { get; }

    /// <summary>Manufacturer database status and first-run download banner.</summary>
    public VendorDataViewModel VendorData { get; }

    /// <summary>Module 02 — IP Configuration instances (one per interface), docked or floating.</summary>
    public ObservableCollection<IpInstanceViewModel> IpInstances { get; } = [];

    /// <summary>The view shows the IPv4 review / editor dialog of an instance.</summary>
    public event EventHandler<Ipv4EditViewModel>? Ipv4EditorRequested;

    /// <summary>The view shows the IP profiles window of an instance.</summary>
    public event EventHandler<IpProfilesViewModel>? IpProfilesRequested;

    /// <summary>The view brings an instance into view (docked) or activates its window (floating).</summary>
    public event EventHandler<IpInstanceViewModel>? IpFocusRequested;

    /// <summary>Shows the Phase 6 dashboard instead of the workspace (kept as a reference; nothing removed).</summary>
    public bool ShowClassicDashboard { get => _showClassicDashboard; set => SetProperty(ref _showClassicDashboard, value); }

    public AsyncRelayCommand StopCommand { get; }

    public RelayCommand OpenSettingsCommand { get; }

    public RelayCommand RefreshPublicIpCommand { get; }

    public MonitoringEngine Engine => _engine;

    /// <summary>Phase 6.4: the application's Pulse Core (every recurring ICMP / DNS probe goes through it).</summary>
    public PulseCore Pulse { get; }

    public EventLogService Log => _log;

    public MonitoringSettings Settings => _settings;

    /// <summary>
    /// r5.2.1: "Version 6.5-r5.2.1" — the delivery version from release.json, carried by the informational version set at
    /// build time (Directory.Build.props); the assembly version stays the product's semantic version.
    /// </summary>
    public string Version { get; } = VersionText(typeof(MainViewModel).Assembly);

    /// <summary>The visible version of an assembly: its informational version without a "+commit" suffix, else its version.</summary>
    public static string VersionText(System.Reflection.Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var informational = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plus = informational.IndexOf('+', StringComparison.Ordinal);
            return "Version " + (plus > 0 ? informational[..plus] : informational);
        }

        return assembly.GetName().Version is { } v ? $"Version {v.Major}.{v.Minor}.{v.Build}" : "Version unknown";
    }

    /// <summary>Settings recovery / fallback / save messages for the user (section A).</summary>
    public ObservableCollection<string> Notices { get; } = [];

    public ObservableCollection<EventLogLine> LogLines { get; } = [];

    public ChartSeries GatewaySeries { get; } = new();

    public ChartSeries InternetSeries { get; } = new();

    public ChartSeries DnsSeries { get; } = new();

    // ----- Section A: header and status --------------------------------------------------------------

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (SetProperty(ref _isRunning, value))
            {
                StartCommand.RaiseCanExecuteChanged();
                StopCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ConnectionText { get => _connectionText; private set => SetProperty(ref _connectionText, value); }

    public StatusKind ConnectionKind { get => _connectionKind; private set => SetProperty(ref _connectionKind, value); }

    public string SessionDuration { get => _sessionDuration; private set => SetProperty(ref _sessionDuration, value); }

    // ----- Section B: adapter selection -----------------------------------------------------------------

    public bool ShowAllAdapters
    {
        get => _showAllAdapters;
        set
        {
            if (SetProperty(ref _showAllAdapters, value))
            {
                _classicInterfaces.IncludeAllInterfaces = value;
                Interlocked.Exchange(ref _networkDirty, 1);
            }
        }
    }

    public IReadOnlyList<AdapterItem> AdapterChoices { get => _adapterChoices; private set => SetProperty(ref _adapterChoices, value); }

    /// <summary>r5.1 (UX-01): Refresh of the Classic adapter list (passive read; the selection is not changed by it).</summary>
    public RelayCommand RefreshAdaptersCommand { get; }

    /// <summary>The adapter actually monitored. Changing it saves the choice and restarts monitoring cleanly.</summary>
    public AdapterItem? SelectedAdapter
    {
        get => _selectedAdapter;
        set
        {
            if (SetProperty(ref _selectedAdapter, value) && !_suppressAdapterChange && value is not null && value.Info.Id != _adapter?.Id)
            {
                _ = ChangeAdapterAsync(value.Info);
            }
        }
    }

    /// <summary>Shown while the saved adapter is missing: never pretend the fallback is the saved adapter.</summary>
    public string? AdapterNotice { get => _adapterNotice; private set => SetProperty(ref _adapterNotice, value); }

    // ----- Sections C and D: Wi-Fi and IP -----------------------------------------------------------------

    public IReadOnlyList<DetailRow> IpRows { get => _ipRows; private set => SetProperty(ref _ipRows, value); }

    public IReadOnlyList<DetailRow> WifiRows { get => _wifiRows; private set => SetProperty(ref _wifiRows, value); }

    public bool IsWifi { get => _isWifi; private set => SetProperty(ref _isWifi, value); }

    // ----- Sections E and F: chart and statistics ---------------------------------------------------------------

    public ProbePanelState? Gateway { get => _gateway; private set => SetProperty(ref _gateway, value); }

    public ProbePanelState? Internet { get => _internet; private set => SetProperty(ref _internet, value); }

    public ProbePanelState? Dns { get => _dns; private set => SetProperty(ref _dns, value); }

    public IReadOnlyList<TimeSpan> ChartHistoryOptions => HistoryOptions;

    public TimeSpan ChartHistory { get => _chartHistory; set => SetProperty(ref _chartHistory, value); }

    /// <summary>Right edge of the chart (engine clock). Changes about 10 times per second while monitoring.</summary>
    public TimeSpan ChartNow { get => _chartNow; private set => SetProperty(ref _chartNow, value); }

    public TimeSpan IcmpInterval => _settings.IcmpInterval;

    public TimeSpan DnsInterval => _settings.DnsInterval;

    public bool ShowGateway { get => _showGateway; set => SetProperty(ref _showGateway, value); }

    public bool ShowInternet { get => _showInternet; set => SetProperty(ref _showInternet, value); }

    public bool ShowDns { get => _showDns; set => SetProperty(ref _showDns, value); }

    // ----- Section G: diagnosis; tray --------------------------------------------------------------------------

    public DiagnosticBanner Banner { get => _banner; private set => SetProperty(ref _banner, value); }

    public TrayState TrayState { get => _trayState; private set => SetProperty(ref _trayState, value); }

    public string QuickView { get => _quickView; private set => SetProperty(ref _quickView, value); }

    /// <summary>First IPv4 address of the monitored adapter (tray "Copy IP").</summary>
    public string? LocalIp => _ip?.IPv4Addresses.FirstOrDefault()?.Address.ToString();

    // ----- Commands ------------------------------------------------------------------------------------------------

    public async Task StartAsync()
    {
        if (IsRunning || _adapter is null)
        {
            return;
        }

        if (await _engine.StartAsync(_settings).ConfigureAwait(true))
        {
            IsRunning = true;
            RequestPublicIp(force: false);
            Tick();
        }
    }

    public async Task StopAsync()
    {
        await _engine.StopAsync().ConfigureAwait(true);
        IsRunning = false;
        Tick();
    }

    /// <summary>New editor for the Settings window.</summary>
    public SettingsViewModel CreateSettingsEditor() =>
        new(_settings, $"{_services.Settings.Location.FilePath}\n{_services.Settings.Location.Reason}");

    /// <summary>Applies and saves settings from the Settings window (controlled restart when needed).</summary>
    public async Task<bool> ApplyEditedSettingsAsync(SettingsViewModel editor)
    {
        ArgumentNullException.ThrowIfNull(editor);
        if (!editor.TryBuild(out var edited))
        {
            return false;
        }

        await ApplySettingsAsync(edited).ConfigureAwait(true);
        return true;
    }

    // ----- Update loop -----------------------------------------------------------------------------------------------

    /// <summary>Called on the UI thread about 10 times per second (and after commands).</summary>
    public void Tick()
    {
        if (_disposed)
        {
            return;
        }

        ApplyBackgroundResults();
        ScheduleBackgroundWork();
        SyncGlobalMode(); // r5.3: Dock aggregate follows header toggles too
        SyncDockVisibility();

        var snapshot = _engine.GetSnapshot();
        var report = _diagnostics.Evaluate(snapshot);
        if (IsRunning)
        {
            _log.ObserveDiagnosis(report);
        }

        AccessPoint.Tick();
        ProbeMonitor.Refresh(rowsToo: false); // Phase 6.4.1: Dock icon summary only (an in-memory snapshot, no network work)
        foreach (var pulsator in Pulsators)
        {
            pulsator.Tick(); // Phase 6.5: leases follow the interface; readings and chart
        }
        ModuleKit.Tick(); // 6.5-r4: modules of the generic path that asked for the tick
        foreach (var instance in IpInstances)
        {
            instance.Tick();
        }

        UpdateReadCycle();
        Banner = DiagnosticBanner.From(report);
        var running = snapshot.State == MonitoringState.Running;
        Gateway = ProbePanelMapper.Map(snapshot.Probes[ProbeKind.Gateway], report.Probes[ProbeKind.Gateway], running);
        Internet = ProbePanelMapper.Map(snapshot.Probes[ProbeKind.Internet], report.Probes[ProbeKind.Internet], running);
        Dns = ProbePanelMapper.Map(snapshot.Probes[ProbeKind.Dns], report.Probes[ProbeKind.Dns], running);
        SessionDuration = snapshot.SessionStartedAt is null ? Format.None : Format.Duration(snapshot.SessionDuration);

        var network = _services.Network.Current;
        (ConnectionText, ConnectionKind) = (running, network.IsConnected) switch
        {
            (false, _) => ("Monitoring stopped", StatusKind.Neutral),
            (true, false) => ($"{network.AdapterName}: disconnected", StatusKind.Error),
            _ => ($"Monitoring {network.AdapterName}", StatusKind.Good),
        };

        UpdateChart(running);
        UpdateLog();
        UpdateTray(report);
    }

    private void UpdateChart(bool running)
    {
        foreach (var (kind, series) in new[] { (ProbeKind.Gateway, GatewaySeries), (ProbeKind.Internet, InternetSeries), (ProbeKind.Dns, DnsSeries) })
        {
            var batch = _engine.GetSamplesAfter(kind, series.ContextId, series.LastSequence);
            series.Append(batch.ContextId, batch.Samples);
        }

        if (running)
        {
            ChartNow = _engine.Now; // scrolls; frozen when stopped so the last minutes stay visible
        }
    }

    private void UpdateLog()
    {
        if (_log.Version == _logVersion)
        {
            return;
        }

        _logVersion = _log.Version;
        LogLines.Clear();
        foreach (var entry in _log.GetEntries().Reverse())
        {
            LogLines.Add(DetailMapper.LogLine(entry)); // newest first
        }
    }

    private void UpdateTray(DiagnosticReport report)
    {
        TrayState = TrayPresentation.StateOf(report);
        QuickView = TrayPresentation.QuickView(
            report.Headline,
            _adapter?.Name,
            DetailMapper.WifiSummary(_wifi),
            LocalIp,
            _publicIpResult is { } publicIp && publicIp.Address.HasValue ? publicIp.Address.Value?.ToString() : null,
            IsRunning ? TrayPresentation.ProbeLine(Gateway) : null,
            IsRunning ? TrayPresentation.ProbeLine(Internet) : null);
    }

    private void ApplyBackgroundResults()
    {
        if (Interlocked.Exchange(ref _pendingAdapters, null) is { } adapters)
        {
            ApplyAdapters(adapters);
        }
        else if (_classicInterfaces.Poll() is { } shared)
        {
            ApplyAdapters(shared); // r5.1: periodic shared read (adapters plugged or removed without notification)
        }

        var ipModuleDirty = false;
        if (Interlocked.Exchange(ref _pendingIp, null) is { } ip)
        {
            _ip = ip;
            OnPropertyChanged(nameof(LocalIp));
            IpRows = DetailMapper.AdapterAndIp(_adapter, _ip, _publicIpResult, _settings.PublicIpLookupEnabled);
            ipModuleDirty = true;
        }


        if (Interlocked.Exchange(ref _pendingWifi, null) is { } wifi)
        {
            _wifi = wifi;
            WifiRows = DetailMapper.Wifi(wifi);
            if (ApSharesClassicRead)
            {
                AccessPoint.Update(wifi, true); // same adapter: one read serves both
            }
            if (wifi.Status == WifiStatus.Error)
            {
                _wifiError = true;
            }
            else
            {
                _wifiError = false;
                _lastWifiSuccess = _services.Clock.Elapsed;
                _lastWifiSuccessUtc = _services.Time.GetUtcNow();
            }
        }

        if (_apWifiRead.Take(_services.Clock.Elapsed, _services.Time.GetUtcNow()) is { } apWifi && !ApSharesClassicRead)
        {
            AccessPoint.Update(apWifi, true);
        }

        if (Interlocked.Exchange(ref _pendingPublicIp, null) is { } publicIp)
        {
            _publicIpResult = publicIp;
            IpRows = DetailMapper.AdapterAndIp(_adapter, _ip, _publicIpResult, _settings.PublicIpLookupEnabled);
            ipModuleDirty = true;
        }

        _ = ipModuleDirty;
    }

    private void ScheduleBackgroundWork()
    {
        var now = _services.Clock.Elapsed;
        var adapterId = _adapter?.Id;
        var networkChanged = Interlocked.Exchange(ref _networkDirty, 0) == 1;

        if (networkChanged)
        {
            var all = ShowAllAdapters;
            _ = Task.Run(() => _pendingAdapters = all ? _services.AllAdapters() : _services.Adapters.GetAdapters());
        }

        if (adapterId is not null && (networkChanged || Due(now, _lastIpRefresh, IpRefresh)) && Interlocked.CompareExchange(ref _ipBusy, 1, 0) == 0)
        {
            _lastIpRefresh = now;
            _ = Task.Run(() =>
            {
                try
                {
                    _pendingIp = _services.Adapters.GetIpConfiguration(adapterId) ?? new IpConfiguration();
                }
                finally
                {
                    Volatile.Write(ref _ipBusy, 0);
                }
            });

            if (networkChanged && IsRunning)
            {
                RequestPublicIp(force: false);
            }
        }

        // One read at a time (_wifiBusy), never on the UI thread; cadence set in the Access Point module.
        if (adapterId is not null && IsWifi && Due(now, _lastWifiRefresh, WifiInterval) && Interlocked.CompareExchange(ref _wifiBusy, 1, 0) == 0)
        {
            _lastWifiRefresh = now;
            _ = Task.Run(() =>
            {
                try
                {
                    _pendingWifi = _services.Wifi.GetWifiInfo(adapterId);
                }
                catch (Exception)
                {
                    // Never shown as a successful sample: the module reports the failure (red strip).
                    Volatile.Write(ref _wifiReadFailed, 1);
                }
                finally
                {
                    Volatile.Write(ref _wifiBusy, 0);
                }
            });
        }

        if (!ApSharesClassicRead)
        {
            _apWifiRead.TryStart(now, WifiInterval); // r5.2.1: the Access Point's own source
        }
    }

    /// <summary>r5.2.1: the Access Point's source is the Classic Wi-Fi adapter: it uses the Classic read (no second read).</summary>
    private bool ApSharesClassicRead =>
        IsWifi && _adapter is not null && string.Equals(_adapter.Id, AccessPoint.SourceId, StringComparison.OrdinalIgnoreCase);

    /// <summary>Interval between Wi-Fi reads, from the Access Point module setting (1, 2, 5 or 10 s).</summary>
    public TimeSpan WifiInterval => TimeSpan.FromSeconds(Workspace.Layout.AccessPointRefreshSeconds);

    /// <summary>Progress toward the next Wi-Fi read and its state, for the strip at the top of the module.</summary>
    private void UpdateReadCycle()
    {
        if (!ApSharesClassicRead)
        {
            var (progress, cycle) = _apWifiRead.Cycle(_services.Clock.Elapsed, WifiInterval);
            AccessPoint.SetReadCycle(progress, cycle, _apWifiRead.LastSuccessUtc);
            return;
        }

        if (_adapter is null || !IsWifi)
        {
            AccessPoint.SetReadCycle(0, ReadCycleState.Idle, _lastWifiSuccessUtc);
            return;
        }

        if (Interlocked.Exchange(ref _wifiReadFailed, 0) == 1)
        {
            _wifiError = true;
        }

        var now = _services.Clock.Elapsed;
        var interval = WifiInterval;
        var sinceRequest = _lastWifiRefresh is { } request ? now - request : TimeSpan.Zero;
        var staleAfter = TimeSpan.FromTicks(Math.Max(interval.Ticks * 3, TimeSpan.FromSeconds(5).Ticks));
        ReadCycleState state;
        if (_wifiError)
        {
            state = ReadCycleState.Error;
        }
        else if (_lastWifiSuccess is { } ok ? now - ok > staleAfter : sinceRequest > staleAfter)
        {
            state = ReadCycleState.Stale;
        }
        else if (Volatile.Read(ref _wifiBusy) == 1 && sinceRequest > TimeSpan.FromSeconds(1))
        {
            state = ReadCycleState.Reading;
        }
        else
        {
            state = ReadCycleState.Waiting;
        }

        AccessPoint.SetReadCycle(sinceRequest / interval, state, _lastWifiSuccessUtc);
    }

    private static bool Due(TimeSpan now, TimeSpan? last, TimeSpan interval) => last is not { } previous || now - previous >= interval;

    /// <summary>Public IP: only when enabled in settings, on demand (start, network change, refresh button).</summary>
    private void RequestPublicIp(bool force)
    {
        if (!_settings.PublicIpLookupEnabled || Interlocked.CompareExchange(ref _publicIpBusy, 1, 0) != 0)
        {
            return;
        }

        var source = _services.Network.Current.SourceAddress;
        _ = Task.Run(async () =>
        {
            try
            {
                _pendingPublicIp = await _services.PublicIp.LookupAsync(source, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _publicIpBusy, 0);
            }
        });
        _ = force; // the service itself enforces its cache and minimum interval
    }

    private void ApplyAdapters(IReadOnlyList<NetworkAdapterInfo> adapters)
    {
        AccessPoint.ApplyAdapters(adapters); // r5.2.1: the AP's Wi-Fi source follows the same passive read
        var items = adapters.Select(AdapterItem.From).ToList();

        // The saved adapter is back: return to it (it was never overwritten).
        if (_savedAdapterMissing is not null && _settings.SelectedAdapterId is { } savedId
            && adapters.FirstOrDefault(a => string.Equals(a.Id, savedId, StringComparison.OrdinalIgnoreCase)) is { } saved)
        {
            _savedAdapterMissing = null;
            AdapterNotice = null;
            _log.Add(Severity.Success, EventCategory.Network, $"Saved adapter {saved.Name} is available again");
            _ = SwitchToAdapterAsync(saved, persist: false);
        }

        // Keep the monitored adapter visible even if it disappeared from the list (shown as gone).
        if (_adapter is not null && items.All(i => i.Info.Id != _adapter.Id))
        {
            items.Insert(0, new AdapterItem(_adapter, $"{_adapter.Name} — not present"));
        }

        _suppressAdapterChange = true;
        try
        {
            AdapterChoices = items;
            SelectedAdapter = items.FirstOrDefault(i => i.Info.Id == _adapter?.Id);
            if (_adapter is not null && items.FirstOrDefault(i => i.Info.Id == _adapter.Id) is { } current)
            {
                _adapter = current.Info;
                IsWifi = _adapter.Kind == AdapterKind.WiFi;
            }
        }
        finally
        {
            _suppressAdapterChange = false;
        }

        StartCommand.RaiseCanExecuteChanged();
        UpdateIpTile();
    }

    private Task ChangeAdapterAsync(NetworkAdapterInfo adapter)
    {
        _savedAdapterMissing = null;
        AdapterNotice = null;
        return SwitchToAdapterAsync(adapter, persist: true);
    }

    private async Task SwitchToAdapterAsync(NetworkAdapterInfo adapter, bool persist)
    {
        _adapter = adapter;
        IsWifi = adapter.Kind == AdapterKind.WiFi;
        _wifi = null;
        _ip = null;
        _publicIpResult = null;
        WifiRows = DetailMapper.Wifi(null);
        IpRows = DetailMapper.AdapterAndIp(adapter, null, null, _settings.PublicIpLookupEnabled);
        _lastWifiRefresh = null;
        _lastWifiSuccess = null;
        _lastWifiSuccessUtc = null;
        _wifiError = false;
        StartCommand.RaiseCanExecuteChanged();

        var next = persist
            ? _settings with { SelectedAdapterId = adapter.Id, SelectedAdapterName = adapter.Name }
            : _settings;
        if (persist)
        {
            await ApplySettingsAsync(next).ConfigureAwait(true);
        }
        else
        {
            _services.Network.SelectAdapter(adapter.Id);
            if (IsRunning)
            {
                await _engine.RestartAsync(_settings).ConfigureAwait(true);
            }
        }

        Interlocked.Exchange(ref _networkDirty, 1);
    }

    private async Task ApplySettingsAsync(MonitoringSettings next)
    {
        var previous = _settings;
        var result = await SettingsChanges.ApplyAsync(
            _engine,
            previous,
            next,
            id =>
            {
                if (!string.IsNullOrWhiteSpace(id))
                {
                    _services.Network.SelectAdapter(id);
                }
            },
            _log).ConfigureAwait(true);

        _settings = next;
        if (result.DiagnosticsChanged)
        {
            _diagnostics = new DiagnosticEngine(DiagnosticOptions.From(next));
        }

        if (previous.ChartHistory != next.ChartHistory)
        {
            ChartHistory = next.ChartHistory;
        }

        OnPropertyChanged(nameof(IcmpInterval));
        OnPropertyChanged(nameof(DnsInterval));
        RefreshPublicIpCommand.RaiseCanExecuteChanged();
        IpRows = DetailMapper.AdapterAndIp(_adapter, _ip, _publicIpResult, next.PublicIpLookupEnabled);

        Save(next);
    }

    /// <summary>Saves; a protected file (newer version, unreadable) is overwritten only after explicit confirmation.</summary>
    private void Save(MonitoringSettings settings)
    {
        var result = _services.Settings.Save(settings);
        if (!result.Success && result.Message.Contains("Confirm to overwrite", StringComparison.Ordinal)
            && _services.Confirm(result.Message.Replace("Confirm to overwrite it.", "Overwrite it with your new settings?", StringComparison.Ordinal)))
        {
            result = _services.Settings.Save(settings, overwriteProtectedFile: true);
        }

        if (!result.Success)
        {
            Notices.Add(result.Message);
            _log.Add(Severity.Warning, EventCategory.Settings, result.Message);
        }
    }

    /// <summary>Uses a manufacturer database loaded after start-up (loading runs in the background).</summary>
    // ----- Phase 6.2: IP Configuration ------------------------------------------------------------------

    private bool CanUseAdapter(string adapterId, string instanceId) =>
        !IpInstances.Any(i => i.Id != instanceId && string.Equals(i.AdapterId, adapterId, StringComparison.OrdinalIgnoreCase));

    /// <summary>IPv4 addresses of every other interface (local duplicate check before a write).</summary>
    private IReadOnlyList<System.Net.IPAddress> OtherLocalAddresses(string adapterId) =>
        _services.Adapters.GetAdapters()
            .Where(a => !string.Equals(a.Id, adapterId, StringComparison.OrdinalIgnoreCase))
            .SelectMany(a => _services.Adapters.GetIpConfiguration(a.Id)?.IPv4Addresses.Select(i => i.Address) ?? [])
            .ToList();

    /// <summary>
    /// Around an IPv4 write: only the monitoring that uses this interface is paused and restarted (new contexts; the
    /// intentional interruption is not counted as loss). Other interfaces and IP instances continue.
    /// </summary>
    private async Task<Ipv4ChangeResult> AroundReconfigurationAsync(string adapterId, Func<Task<Ipv4ChangeResult>> work)
    {
        var pause = IsRunning && string.Equals(_adapter?.Id, adapterId, StringComparison.OrdinalIgnoreCase);
        if (pause)
        {
            await StopAsync().ConfigureAwait(true);
            _log.Add(Severity.Information, EventCategory.Monitoring,
                $"Monitoring of {_adapter?.Name} paused for an IPv4 change: this interruption is intentional and not counted as packet loss.");
        }

        try
        {
            return await work().ConfigureAwait(true);
        }
        finally
        {
            Interlocked.Exchange(ref _networkDirty, 1);
            _lastIpRefresh = null;
            if (pause)
            {
                await StartAsync().ConfigureAwait(true);
                if (IsRunning)
                {
                    _log.Add(Severity.Information, EventCategory.Monitoring, "Monitoring resumed after the IPv4 change (new measurement contexts).");
                }
            }
        }
    }

    private IpInstanceViewModel CreateIpInstance(IpInstanceLayout entry, bool save)
    {
        var vm = new IpInstanceViewModel(entry.InstanceId, entry.AdapterId, _ipServices)
        {
            PingTarget = entry.PingTarget,
        };
        // 6.5-r2: the common window contract. r5.2: a saved entry without a recorded mode keeps the full (Advanced) view
        // it had before r5.2; a brand-new instance (save) starts in its default Simple view.
        vm.ApplyWindowState(save && entry.Mode is null ? entry.WindowState : entry.WindowState.SavedBeforeModes());
        entry = entry with { Mode = vm.PresentationMode }; // recorded from the first save on
        vm.EditorRequested += (_, editor) => Ipv4EditorRequested?.Invoke(this, editor);
        vm.ProfilesRequested += (_, profiles) => IpProfilesRequested?.Invoke(this, profiles);
        vm.FocusOtherRequested += (_, adapterId) =>
        {
            if (IpInstances.FirstOrDefault(i => string.Equals(i.AdapterId, adapterId, StringComparison.OrdinalIgnoreCase)) is { } other)
            {
                IpFocusRequested?.Invoke(this, other);
            }
        };
        vm.SetMode(IsCompactMode);
        WireModule(vm);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is HostedModule.PresentationProperty or nameof(IpInstanceViewModel.IsPinned)
                or nameof(IpInstanceViewModel.AdapterId) or nameof(IpInstanceViewModel.PingTarget))
            {
                Workspace.UpdateIp(vm.InstanceId, l => l.WithWindowState(vm.WindowState with { Bounds = l.Bounds }) with
                {
                    AdapterId = vm.AdapterId, PingTarget = vm.PingTarget, Zone = vm.Zone,
                });
                if (e.PropertyName == nameof(IpInstanceViewModel.AdapterId))
                {
                    UpdateIpTile();
                }
            }
        };
        IpInstances.Add(vm);
        Workspace.AddIp(vm, entry, save);
        return vm;
    }

    /// <summary>
    /// Palette / drop: a new instance for the next connected physical adapter without one. When every adapter already has
    /// an instance, the existing one is shown instead (never a duplicate).
    /// </summary>
    /// <param name="adapterId">Adapter, or null for the next eligible one.</param>
    /// <param name="zone">Zone (drop), or null.</param>
    public IpInstanceViewModel? AddIpInstance(string? adapterId, DockZone? zone)
    {
        if (adapterId is not null && IpInstances.FirstOrDefault(i => string.Equals(i.AdapterId, adapterId, StringComparison.OrdinalIgnoreCase)) is { } existing)
        {
            ShowExisting(existing);
            return existing;
        }

        adapterId ??= NextEligibleAdapter()?.Id;
        if (adapterId is null && IpInstances.Count > 0)
        {
            ShowExisting(IpInstances[0]);
            return IpInstances[0];
        }

        // Phase 6.2.2: an interface opened again gets its remembered placement (pin, window, ping target, zone).
        // Desktop-only use (Workspace hidden): opened in its own window; a drop in a zone docks it there.
        var remembered = Workspace.TakeClosedIp(adapterId);
        var entry = (remembered is null ? new IpInstanceLayout(Guid.NewGuid(), adapterId, zone ?? DockZone.Right, false, null, false, IpInstanceViewModel.DefaultPingTarget)
                     : remembered with { Mode = remembered.Mode ?? ModulePresentationMode.Advanced }) // r5.2: saved before modes
            .Reopened();
        // Phase 6.3.2-a1: an explicit opening shows the instance where its single presentation says — detached: its
        // window; Workspace-assigned: its zone (expanded) or a recalled window (collapsed shell, zone kept). A drop in a
        // zone docks it there.
        entry = zone is { } z ? entry with { Zone = z, Floating = false, Recalled = false } : OpeningPresentation(entry);
        var vm = CreateIpInstance(entry, save: true);
        UpdateIpTile();
        TouchIp(vm);
        vm.RequestWindowActivation(); // explicit opening: a window comes to the front (docked: nothing)
        return vm;
    }

    /// <summary>
    /// An instance asked again (one per interface): shown where its presentation says (never a duplicate); the view is
    /// told too (it brings it into view / highlights it — idempotent).
    /// </summary>
    private void ShowExisting(IpInstanceViewModel existing)
    {
        ActivateModule(existing);
        IpFocusRequested?.Invoke(this, existing);
    }

    /// <summary>
    /// Phase 6.3.2-a1: how an explicit opening presents a remembered placement — detached: its window; Workspace-assigned:
    /// a recalled window while the shell is collapsed, its zone otherwise.
    /// </summary>
    private IpInstanceLayout OpeningPresentation(IpInstanceLayout entry) =>
        entry.Floating && !entry.Recalled ? entry
        : IsCompactMode ? entry with { Floating = true, Recalled = true }
        : entry with { Floating = false, Recalled = false };

    /// <summary>Close: the instance stops (ping included) and its adapter becomes available again in the palette.</summary>
    /// <param name="instanceId">Instance.</param>
    public void CloseIpInstance(Guid instanceId)
    {
        if (IpInstances.FirstOrDefault(i => i.InstanceId == instanceId) is not { } vm)
        {
            return;
        }

        vm.Dispose(); // Phase 6.3.2-a1: its placement (zone, bounds, hosting) is remembered for an explicit reopening
        IpInstances.Remove(vm);
        Workspace.RemoveIp(instanceId);
        UpdateIpTile();
    }

    /// <summary>Saves a floating instance's window position (called by the view after a move or resize).</summary>
    /// <param name="vm">Instance.</param>
    public void SaveIpWindow(IpInstanceViewModel vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        Workspace.UpdateIp(vm.InstanceId, l => l with { Bounds = vm.Bounds, Pinned = vm.IsPinned });
    }

    // ----- Phase 6.2.2: module host, Launcher, Workspace vs desktop ----------------------------------------------

    /// <summary>The compact Launcher (instrument states, add IP instance, Workspace toggle).</summary>
    public LauncherViewModel Launcher { get; }

    /// <summary>Tray menu / Launcher: shows the main Workspace.</summary>
    public RelayCommand ShowWorkspaceCommand { get; }

    /// <summary>Tray menu: shows the Launcher.</summary>
    public RelayCommand ShowLauncherCommand { get; }

    /// <summary>Saved desktop state (Launcher and Workspace visibility, Launcher window).</summary>
    public DesktopLayout Desktop => _desktop;

    /// <summary>
    /// Main Workspace (dashboard) shown. Hiding it never closes instruments or exits: floating windows stay, docked
    /// modules keep their place and come back with it. False = desktop-only use.
    /// </summary>
    public bool IsWorkspaceVisible
    {
        get => _desktop.WorkspaceVisible;
        set
        {
            // Phase 6.2.2-a4: one Pulse shell — expanded (Workspace) implies the shell is shown.
            var next = _desktop with { WorkspaceVisible = value, LauncherVisible = value || _desktop.LauncherVisible };
            var shellChanged = next.LauncherVisible != _desktop.LauncherVisible;
            SetDesktop(next, nameof(IsWorkspaceVisible));
            if (shellChanged)
            {
                OnPropertyChanged(nameof(IsLauncherVisible));
            }

            ApplyModeToModules();
        }
    }

    /// <summary>Launcher shown. Hiding it is not Quit (the tray menu shows it again).</summary>
    public bool IsLauncherVisible
    {
        get => _desktop.LauncherVisible;
        set
        {
            // Phase 6.2.2-a4: hiding the Pulse shell hides it in either mode; it comes back compact (Pulse Dock).
            var next = _desktop with { LauncherVisible = value, WorkspaceVisible = value && _desktop.WorkspaceVisible };
            var modeChanged = next.WorkspaceVisible != _desktop.WorkspaceVisible;
            SetDesktop(next, nameof(IsLauncherVisible));
            if (modeChanged)
            {
                OnPropertyChanged(nameof(IsWorkspaceVisible));
                OnPropertyChanged(nameof(IsShellTopmost));
                ApplyModeToModules();
            }
        }
    }

    /// <summary>Tray "Show Pulse Dock": the shell, compact (docked content hidden, nothing closed).</summary>
    public void ShowPulseDock()
    {
        IsWorkspaceVisible = false;
        IsLauncherVisible = true;
    }

    /// <summary>Tray "Show Pulse Workspace": the same shell, expanded.</summary>
    public void ShowPulseWorkspace() => IsWorkspaceVisible = true;

    /// <summary>
    /// Tray double-click (Phase 6.2.2-a4): a hidden shell comes back compact; a visible shell is only brought forward in its
    /// current mode (the view activates it). Never another widget, never a second shell.
    /// </summary>
    public void RecallShellFromTray()
    {
        if (!IsLauncherVisible)
        {
            ShowPulseDock();
        }
    }

    /// <summary>Saves the expanded shell's normal bounds and maximized state (called by the view).</summary>
    /// <param name="bounds">Normal (restore) bounds, DIPs.</param>
    /// <param name="maximized">Maximized within the monitor work area.</param>
    public void SaveExpandedWindow(WindowBounds? bounds, bool maximized) =>
        SetDesktop(_desktop with { ExpandedBounds = bounds ?? _desktop.ExpandedBounds, ExpandedMaximized = maximized }, null);

    /// <summary>Launcher always on top.</summary>
    public bool IsLauncherPinned
    {
        get => _desktop.LauncherPinned;
        set => SetDesktop(_desktop with { LauncherPinned = value }, nameof(IsLauncherPinned));
    }

    /// <summary>Saves the Launcher position (called by the view after a move).</summary>
    /// <param name="bounds">Window bounds (DIPs).</param>
    public void SaveLauncherWindow(WindowBounds bounds) => SetDesktop(_desktop with { LauncherBounds = bounds }, null);

    /// <summary>Saves a module window's position and pin (any module type).</summary>
    /// <param name="module">Module.</param>
    public void SaveModuleWindow(HostedModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        Workspace.SaveWindow(module); // 6.5-r3: every module type through its placement (common contract)
    }

    /// <summary>Open instruments (Access Point when open, every IP instance), whatever their placement.</summary>
    /// <remarks>6.5-r3: modules of the common hosting path come from the Workspace (no per-type list here).</remarks>
    public IReadOnlyList<HostedModule> OpenModules =>
        (Workspace.IsAccessPointOpen ? new HostedModule[] { AccessPoint } : []).Concat<HostedModule>(IpInstances)
        .Concat(Workspace.HostedModules).ToList();

    /// <summary>An instrument was opened, closed, docked, detached, minimised or restored (window host, Launcher, tray).</summary>
    public event EventHandler? ModulesChanged;

    /// <summary>A docked instrument must be shown in the Workspace (the view shows the Workspace and scrolls to it).</summary>
    public event EventHandler<HostedModule>? ModuleFocusRequested;

    /// <summary>
    /// Explicit tray double-click (Phase 6.2.2-a3): always Pulse Dock, whatever is open, detached, docked or hidden. Pure:
    /// deciding changes nothing (no Workspace, no instrument, no pin).
    /// </summary>
    public TrayTarget TrayRoute() => TrayTarget.Launcher;

    private readonly List<Guid> _recentIp = [];

    /// <summary>Records an explicit use of an IP instance (opened, shown, recalled) for the Pulse Dock IP tile.</summary>
    private void TouchIp(IpInstanceViewModel vm)
    {
        _recentIp.Remove(vm.InstanceId);
        _recentIp.Insert(0, vm.InstanceId);
        if (_recentIp.Count > 64)
        {
            _recentIp.RemoveAt(_recentIp.Count - 1);
        }
    }

    /// <summary>The open IP instance the Pulse Dock IP tile recalls: the last explicitly used one still open, else the first open one.</summary>
    public IpInstanceViewModel? LastUsedIp() =>
        _recentIp.Select(id => IpInstances.FirstOrDefault(i => i.InstanceId == id)).FirstOrDefault(i => i is not null)
        ?? IpInstances.FirstOrDefault();

    /// <summary>
    /// Phase 6.3.2-a1 Pulse Dock IP tile, in both shell modes: if any open IP instance is visibly presented (shown window,
    /// or docked in the expanded Workspace), every IP instance is hidden; if none is, every one is shown where its
    /// presentation says (minimised windows are restored). Only the IP family; never Close, never the network or
    /// monitoring. False (nothing done) when no IP instance is open: the view shows the flyout.
    /// </summary>
    public bool ToggleIpFamily() => ToggleFamily(IpInstances.Cast<HostedModule>().ToList(), LastUsedIp());

    /// <summary>Family show / hide for any multi-instance widget type (the convention for later module types).</summary>
    /// <param name="family">Open instances of one type, in a stable order.</param>
    /// <param name="focus">The instance whose window is brought forward on Show (others are shown without activation).</param>
    /// <returns>False when the family is empty.</returns>
    public bool ToggleFamily(IReadOnlyList<HostedModule> family, HostedModule? focus)
    {
        ArgumentNullException.ThrowIfNull(family);
        if (family.Count == 0)
        {
            return false;
        }

        if (family.Any(m => m.IsVisiblyPresented))
        {
            foreach (var module in family)
            {
                module.Hide();
            }

            return true;
        }

        foreach (var module in family.Where(m => !ReferenceEquals(m, focus)))
        {
            module.Show(activate: false);
        }

        if (focus is not null && family.Contains(focus))
        {
            focus.Show(); // shown last: its window ends in the foreground
        }

        return true;
    }

    /// <summary>
    /// Opens the closed Access Point module: in its own window in desktop-only use (or when it was floating), else in its
    /// last zone. An open module is shown instead.
    /// </summary>
    public void OpenAccessPoint()
    {
        if (Workspace.IsAccessPointOpen)
        {
            ActivateModule(AccessPoint);
            return;
        }

        // Phase 6.3.2-a1: detached → its window; Workspace-assigned → its zone, or a recalled window when collapsed.
        var detached = Workspace.Layout.AccessPointFloating && !Workspace.Layout.AccessPointRecalled;
        Workspace.OpenAccessPoint(floating: detached || IsCompactMode, recalled: !detached && IsCompactMode);
        AccessPoint.RequestWindowActivation();
    }

    /// <summary>Launcher click / tray: restore and bring forward a window, or show a docked module in the Workspace.</summary>
    /// <param name="module">Open module.</param>
    public void ActivateModule(HostedModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        if (module is IpInstanceViewModel used)
        {
            TouchIp(used);
        }

        // Phase 6.3.2-a1: shown where its presentation says; never expands the shell (a Workspace-assigned widget is
        // recalled as a window while collapsed).
        if (module.Show())
        {
            ModuleFocusRequested?.Invoke(this, module);
            if (module is IpInstanceViewModel ip)
            {
                ip.RequestAttention();
            }
        }
    }

    /// <summary>
    /// Phase 6.3.2-a1 Pulse Dock tile (Access Point) / flyout row (one IP instance), in both shell modes: visibly
    /// presented → hidden (keeps running); otherwise shown as <see cref="ActivateModule"/> does. Never expands the shell.
    /// </summary>
    public void ToggleModule(HostedModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        if (module.IsVisiblyPresented)
        {
            module.Hide();
            return;
        }

        ActivateModule(module);
    }

    // ----- Phase 6.3.2: dual mode — compact memory --------------------------------------------------------------

    /// <summary>Compact mode: Pulse Dock (also while the shell is hidden in the tray). Expanded: Pulse Workspace.</summary>
    public bool IsCompactMode => !_desktop.WorkspaceVisible;

    /// <summary>
    /// r5.1 (BUG-01): the shell window stays on top only as a pinned Pulse Dock. Pin is a Pulse Dock setting; the expanded
    /// Workspace is an ordinary application window (it no longer inherits the Dock's always-on-top). Module windows keep
    /// their own pins.
    /// </summary>
    public bool IsShellTopmost => _desktop.LauncherPinned && !_desktop.WorkspaceVisible;

    /// <summary>
    /// Phase 6.3.2-a1 migration of a 6.3.2 file: backup copy of the settings file first, then the unified layout and
    /// the desktop section without its compact memory are saved together. A failed backup keeps the old file untouched
    /// (the merged presentation is used for this session and saved with the next change).
    /// </summary>
    private void MigratePresentation(AppServices services, WorkspaceLayout layout, DesktopLayout desktop, ICollection<string> warnings)
    {
        try
        {
            services.Settings.SaveBackupCopy("before-6.3.2-a1");
        }
        catch (IOException ex)
        {
            warnings.Add($"Window placement memory: the backup copy could not be written ({ex.Message}); the settings file was not migrated yet.");
            return;
        }

        var saved = services.Settings.SaveWithSections(_settings, new Dictionary<string, JsonNode?>
        {
            [WorkspaceSection] = layout.ToJson(),
            [DesktopSection] = desktop.ToJson(),
        });
        if (!saved.Success)
        {
            warnings.Add("Window placement memory: " + saved.Message);
        }
    }

    /// <summary>
    /// Mode switch (Phase 6.3.2-a1): every live widget only learns the shell mode. No presentation changes — windows stay
    /// exactly as they are (same window, position, size, visibility, minimised state, pin), docked widgets keep their
    /// zone and order (hidden with the work area, shown again with it); no instance, draft, probe or network setting is
    /// touched.
    /// </summary>
    private void ApplyModeToModules()
    {
        var compact = IsCompactMode;
        AccessPoint.SetMode(compact);
        ProbeLauncher.SetMode(compact);
        ModuleKit.SetMode(compact);
        foreach (var pulsator in Pulsators)
        {
            pulsator.SetMode(compact);
        }
        foreach (var ip in IpInstances)
        {
            ip.SetMode(compact);
        }

        RaiseModulesChanged();
    }

    /// <summary>Friendly name of a present interface, or null (removed interfaces are not offered again).</summary>
    /// <param name="adapterId">Interface GUID.</param>
    public string? AdapterName(string adapterId) => AdapterInfo(adapterId)?.Name;

    /// <summary>A present interface, or null.</summary>
    /// <param name="adapterId">Interface GUID.</param>
    public NetworkAdapterInfo? AdapterInfo(string adapterId) =>
        _services.Adapters.GetAdapters().FirstOrDefault(a => string.Equals(a.Id, adapterId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Why quitting now is unsafe (a privileged network change is running), or null.</summary>
    public string? QuitBlocker() => IpInstances.FirstOrDefault(i => i.IsBusy) is { } busy
        ? $"A network change is still running on {busy.Title}. Quitting now does not stop it, but EVA Pulse would no longer check or report its result."
        : null;

    // ----- Phase 6.2.2: start-up options and configuration snapshot ------------------------------------------------

    /// <summary>Applies the start-up policy to the saved layout (session and placement restoration).</summary>
    public static WorkspaceLayout StartupLayout(WorkspaceLayout saved, DesktopLayout desktop)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(desktop);
        var layout = desktop.RestoreLayout ? saved : saved.WithoutPlacement();
        return desktop.RestoreSession ? layout : layout.WithoutSession();
    }

    /// <summary>Pulse Dock setting: open Pulse Workspace at start-up.</summary>
    public bool StartWithWorkspace
    {
        get => _desktop.StartWithWorkspace;
        set => SetDesktop(_desktop with { StartWithWorkspace = value }, nameof(StartWithWorkspace));
    }

    /// <summary>Pulse Dock setting "Restore previous session" (off by default).</summary>
    public bool RestoreSession
    {
        get => _desktop.RestoreSession;
        set => SetDesktop(_desktop with { RestoreSession = value }, nameof(RestoreSession));
    }

    /// <summary>Pulse Dock setting "Restore saved layout" (on by default).</summary>
    public bool RestoreLayout
    {
        get => _desktop.RestoreLayout;
        set => SetDesktop(_desktop with { RestoreLayout = value }, nameof(RestoreLayout));
    }

    /// <summary>Save configuration…: the portable JSON of the current configuration (written by the view to the chosen file).</summary>
    public string ExportConfiguration() =>
        ConfigurationSnapshot.Create(_settings, Workspace.Layout, _desktop, _services.Time.GetUtcNow());

    /// <summary>
    /// Restore configuration…: validates the file, shows a preview, asks for confirmation, asks separately whether to
    /// reopen the saved session, protects edited drafts and running changes, backs up the current settings, writes the
    /// new configuration in one atomic save, then applies it. Never applies Windows IP / DNS settings, never runs a
    /// privileged operation, never starts monitoring. Access point names, IP profiles and DHCP history are kept.
    /// </summary>
    /// <returns>A message for the user (result or reason).</returns>
    public async Task<string> RestoreConfigurationAsync(string? text)
    {
        if (!ConfigurationSnapshot.TryParse(text, out var configuration, out var error) || configuration is null)
        {
            return "Configuration not restored: " + error + " Nothing was changed.";
        }

        if (!_services.Confirm("Restore this configuration? The current EVA Pulse configuration will be replaced (a backup copy is kept)."
                               + Environment.NewLine + Environment.NewLine + configuration.Preview()))
        {
            return "Configuration not restored: cancelled. Nothing was changed.";
        }

        var reopen = configuration.OpenInstruments > 0
                     && _services.Confirm($"Also reopen the {configuration.OpenInstruments} instrument(s) that were open in this configuration? No: they stay closed, their placement is kept.");
        return await ReplaceConfigurationAsync(configuration.Settings, configuration.Workspace, configuration.Desktop, reopen, "before-restore", "Configuration restored")
            .ConfigureAwait(true);
    }

    /// <summary>
    /// Reset to defaults…: after confirmation, default monitoring settings (the selected adapter is kept), default layout
    /// and module preferences, default start-up options; instruments closed. Backup copy first. Access point names, IP
    /// profiles and DHCP history are kept. Nothing is applied to Windows network settings.
    /// </summary>
    public async Task<string> ResetToDefaultsAsync()
    {
        if (!_services.Confirm("Reset EVA Pulse to its default configuration? Monitoring settings, layout, module preferences and start-up options are reset; "
                               + "the selected adapter, access point names and IP profiles are kept. A backup copy of the current settings is kept."))
        {
            return "Reset cancelled. Nothing was changed.";
        }

        var settings = new MonitoringSettings { SelectedAdapterId = _settings.SelectedAdapterId, SelectedAdapterName = _settings.SelectedAdapterName };
        return await ReplaceConfigurationAsync(settings, WorkspaceLayout.Default, DesktopLayout.Default with { WorkspaceVisible = IsWorkspaceVisible }, reopen: false, "before-reset", "Defaults restored")
            .ConfigureAwait(true);
    }

    private async Task<string> ReplaceConfigurationAsync(MonitoringSettings settings, WorkspaceLayout workspace, DesktopLayout desktop, bool reopen, string backupLabel, string done)
    {
        // Safety first: a running privileged change is never interrupted; edited drafts are never dropped silently.
        if (IpInstances.FirstOrDefault(i => i.IsBusy) is { } busy)
        {
            return $"Not applied: a network change is running on {busy.Title}. Try again once it has finished. Nothing was changed.";
        }

        var dirty = IpInstances.Where(i => i.HasUnsavedDraft).ToList();
        if (dirty.Count > 0 && !_services.Confirm($"{dirty.Count} IP instance(s) have an edited draft that is not applied. Close them and lose these drafts?"))
        {
            return "Not applied: edited drafts kept. Nothing was changed.";
        }

        string? backup;
        try
        {
            backup = _services.Settings.SaveBackupCopy(backupLabel);
        }
        catch (IOException ex)
        {
            return $"Not applied: the backup copy of the current settings could not be written ({ex.Message}). Nothing was changed.";
        }

        // Phase 6.3.2-a1: a configuration saved by 6.3.2 carries two presentation memories: merged as at start-up.
        (workspace, desktop) = PresentationMigration.Migrate(workspace, desktop);
        var layout = reopen ? workspace : workspace.WithoutSession();
        var save = _services.Settings.SaveWithSections(settings, new Dictionary<string, JsonNode?>
        {
            [WorkspaceSection] = layout.ToJson(),
            [DesktopSection] = desktop.ToJson(),
        });
        if (!save.Success)
        {
            return "Not applied: " + save.Message + " The current configuration is unchanged.";
        }

        // Saved: now apply at run time. Instruments are released and recreated from the new layout (clean instances).
        // Phase 6.3.2: the new desktop (with its compact memory) is in place before instances are recreated.
        var workspaceVisible = reopen ? desktop.WorkspaceAtStart || desktop.WorkspaceVisible : IsWorkspaceVisible;
        _desktop = desktop with { WorkspaceVisible = workspaceVisible, LauncherVisible = desktop.LauncherVisible || workspaceVisible };
        foreach (var instance in IpInstances.ToList())
        {
            instance.Dispose();
            IpInstances.Remove(instance);
            Workspace.DetachIp(instance.InstanceId);
        }

        Workspace.ReplaceLayout(layout);
        foreach (var entry in layout.IpInstances)
        {
            CreateIpInstance(entry, save: false);
        }

        UpdateIpTile();
        ApplyModeToModules();
        foreach (var name in new[] { nameof(IsWorkspaceVisible), nameof(IsLauncherVisible), nameof(IsLauncherPinned), nameof(IsShellTopmost), nameof(StartWithWorkspace), nameof(RestoreSession), nameof(RestoreLayout) })
        {
            OnPropertyChanged(name);
        }

        await ApplySettingsAsync(settings).ConfigureAwait(true); // monitoring keeps its running / stopped state
        RaiseModulesChanged();
        var message = $"{done}." + (backup is null ? string.Empty : $" Previous settings kept in {backup}.");
        _log.Add(Severity.Information, EventCategory.Settings, message);
        return message;
    }

    internal void ActivateLauncherItem(LauncherItem item)
    {
        if (item.Module is { } module)
        {
            ToggleModule(module); // Phase 6.3.2-a1: show / hide this one widget, in both shell modes
        }
        else if (item.IsAccessPoint)
        {
            OpenAccessPoint();
        }
        else if (item.AdapterId is { } adapterId)
        {
            AddIpInstance(adapterId, null);
        }
    }

    internal void CloseLauncherItem(LauncherItem item) => item.Module?.RequestClose();

    private void WireModule(HostedModule module)
    {
        module.DockRequested += (_, _) => IsWorkspaceVisible = true; // explicit docking shows the Workspace
        module.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(HostedModule.Placement) or nameof(HostedModule.Title))
            {
                RaiseModulesChanged();
            }
        };
    }

    private void RaiseModulesChanged()
    {
        OnPropertyChanged(nameof(IsThemeGalleryVisible));
        OnPropertyChanged(nameof(IsAnyPulsatorVisible));
        OnPropertyChanged(nameof(IsProbeLauncherVisible));
        Launcher?.Sync();
        ModulesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetDesktop(DesktopLayout next, string? property)
    {
        if (next == _desktop)
        {
            return;
        }

        _desktop = next;
        if (property is not null)
        {
            OnPropertyChanged(property);
        }

        OnPropertyChanged(nameof(IsShellTopmost)); // r5.1: pin and mode both decide it
        SaveSection(DesktopSection, next.ToJson());
        Launcher?.Sync();
    }

    private NetworkAdapterInfo? NextEligibleAdapter()
    {
        var adapters = _services.Adapters.GetAdapters();
        bool Free(NetworkAdapterInfo a) => !IpInstances.Any(i => string.Equals(i.AdapterId, a.Id, StringComparison.OrdinalIgnoreCase));
        if (AdapterFilter.DefaultChoice(adapters) is { } preferred && Free(preferred))
        {
            return preferred; // the connected physical adapter (default route first), as the former first-start instance
        }

        return AdapterFilter.Apply(adapters, AdapterView.Active, null).FirstOrDefault(Free)
               ?? AdapterFilter.Apply(adapters, AdapterView.IncludeInactive, null).FirstOrDefault(Free);
    }

    private void UpdateIpTile()
    {
        if (Workspace?.IpTile is not { } tile)
        {
            return;
        }

        tile.SetHint(NextEligibleAdapter() is { } next
            ? $"IP Navigator — click (or drag into a zone) to add an instance for {next.Name}"
            : "IP Navigator — every physical adapter already has an instance: click to show it");
    }

    private bool SaveProfiles() => _profiles.CanSave && SaveSection(IpProfilesSection, _profiles.ToJson());

    public void UseVendors(MacVendorDatabase vendors)
    {
        ArgumentNullException.ThrowIfNull(vendors);
        if (_disposed)
        {
            return; // finished loading after Quit
        }
        _directory.UseVendors(vendors);
        AccessPoint.RefreshIdentity();
        _log.Add(Severity.Information, EventCategory.Application, vendors.IsEmpty
            ? $"{vendors.Source}: access points are named \"Unknown AP\"."
            : $"Manufacturer database: {vendors.Count:N0} prefixes ({vendors.Source}).");
        if (_directory.IsDirty)
        {
            SaveDirectory();
        }
    }

    private void OnApChanged(object? sender, AccessPointChange change)
    {
        if (!change.IsApChange)
        {
            return;
        }

        var from = AccessPoint.NameOf(change.PreviousBssid);
        var to = AccessPoint.NameOf(change.NewBssid);
        var message = change.Kind == AccessPointChangeKind.Roamed
            ? $"AP change: {from} → {to} (seen between two Wi-Fi samples, about 1 s apart)"
            : $"Reconnected to another AP: {from} → {to}"
              + (change.ObservedDisconnection is { } gap ? $" after about {gap.TotalSeconds:0} s disconnected (sample timing, not a measured interruption)" : string.Empty);
        _log.Add(Severity.Information, EventCategory.Network, message);
        if (AccessPoint.SoundEnabled)
        {
            _services.PlayApChangeSound?.Invoke();
        }
    }

    private void SaveDirectory()
    {
        if (SaveSection(AccessPointsSection, _directory.ToJson()))
        {
            _directory.MarkSaved();
        }
    }

    /// <summary>
    /// Saves a workspace section without touching monitoring. A protected file is overwritten only after an
    /// explicit Yes, asked once per session; otherwise the change stays in memory for this session.
    /// </summary>
    private bool SaveSection(string name, JsonNode node)
    {
        var result = _services.Settings.SaveSection(_settings, name, node);
        if (!result.Success && result.Message.Contains("Confirm to overwrite", StringComparison.Ordinal) && !_protectedSectionDeclined)
        {
            if (_services.Confirm(result.Message.Replace("Confirm to overwrite it.", "Overwrite it to save the workspace and access point names?", StringComparison.Ordinal)))
            {
                result = _services.Settings.SaveSection(_settings, name, node, overwriteProtectedFile: true);
            }
            else
            {
                _protectedSectionDeclined = true;
            }
        }

        if (!result.Success && !Notices.Contains(result.Message))
        {
            Notices.Add(result.Message);
            _log.Add(Severity.Warning, EventCategory.Settings, result.Message);
        }

        return result.Success;
    }

    private void OnNetworkChanged(object? sender, NetworkState state) => Interlocked.Exchange(ref _networkDirty, 1);

    /// <summary>Stops monitoring and releases everything owned by the view model.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _services.Network.StateChanged -= OnNetworkChanged;
        foreach (var instance in IpInstances)
        {
            instance.Dispose(); // pings stop; the layout (floating windows included) is already saved
        }

        foreach (var pulsator in Pulsators)
        {
            pulsator.Dispose(); // Phase 6.5: leases released (the layout is already saved)
        }

        if (_power is not null && _powerForward is not null)
        {
            _power.PowerChanged -= _powerForward;
        }

        await _engine.DisposeAsync().ConfigureAwait(false);
        await Pulse.DisposeAsync().ConfigureAwait(false); // last: no background probe after Quit
    }
}
