using System.Globalization;
using System.Net;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Events;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Pulse;
using EvaPulse.Presentation.Interfaces;
using EvaPulse.Presentation.Probes;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.IpConfig;

/// <summary>Everything an IP Configuration instance uses. Shared by all instances; fakes in tests.</summary>
public sealed record IpInstanceServices
{
    /// <summary>IP-capable adapters, connected or not.</summary>
    public required Func<IReadOnlyList<NetworkAdapterInfo>> Adapters { get; init; }

    /// <summary>Every interface (advanced view).</summary>
    public required Func<IReadOnlyList<NetworkAdapterInfo>> AllInterfaces { get; init; }

    /// <summary>
    /// 6.5-r2: shared passive interface context (one list read for every instance). Null: each instance reads through
    /// its own context built from <see cref="Adapters"/> and <see cref="AllInterfaces"/> (same behaviour, tests).
    /// </summary>
    public EvaPulse.Presentation.Interfaces.InterfaceContext? Interfaces { get; init; }

    public required AdapterOperationGate Gate { get; init; }

    public required IpProfileBook Book { get; init; }

    /// <summary>Saves the profiles / previous configurations / DHCP cache section.</summary>
    public required Func<bool> SaveBook { get; init; }

    public required IMonotonicClock Clock { get; init; }

    public TimeProvider Time { get; init; } = TimeProvider.System;

    public IIpv4ConfigurationReader? Reader { get; init; }

    public IIpv4ConfigurationWriter? Writer { get; init; }

    public IDhcpLeaseControl? Dhcp { get; init; }

    public DnsFlushCoordinator? DnsFlush { get; init; }

    /// <summary>ICMP probe for Play / Stop (source-bound), or null.</summary>
    public IProbe? Icmp { get; init; }

    /// <summary>
    /// Phase 6.4: the application's Pulse Core. Play / Stop is a lease on it ("ip:&lt;instance&gt;"): equivalent requests
    /// of other consumers share one stream. Null: monitoring is unavailable (no recurring request is sent directly).
    /// </summary>
    public PulseCore? Pulse { get; init; }

    public AddressConflictChecker? Conflicts { get; init; }

    public IAddressConflictProbe? Arp { get; init; }

    /// <summary>r5.4.4: the optional availability check of the Configuration Overlay (ARP, ICMP, TCP), or null.</summary>
    public AddressAvailabilityChecker? Availability { get; init; }

    public INetworkChangeNotifier? Notifier { get; init; }

    public Func<string, bool> Confirm { get; init; } = _ => false;

    public Action<Severity, EventCategory, string> Log { get; init; } = (_, _, _) => { };

    /// <summary>False when another instance already shows this adapter (one instance per adapter).</summary>
    public Func<string, string, bool> CanUseAdapter { get; init; } = (_, _) => true;

    /// <summary>
    /// Runs a write on an adapter; the application pauses and rebinds only the monitoring that uses this adapter
    /// (intentional reconfiguration is not counted as loss). Default: runs it directly.
    /// </summary>
    public Func<string, Func<Task<Ipv4ChangeResult>>, Task<Ipv4ChangeResult>> AroundReconfiguration { get; init; } = (_, work) => work();
}

/// <summary>Window position of a floating instance (device-independent pixels).</summary>
/// <param name="Left">Left.</param>
/// <param name="Top">Top.</param>
/// <param name="Width">Width.</param>
/// <param name="Height">Height.</param>
public sealed record WindowBounds(double Left, double Top, double Width, double Height);

/// <summary>
/// Module 02 — IP Configuration, one instance per interface (stable GUID), docked or floating.
/// Live, truthful state of the interface (link, address, lease) updated from Windows notifications with a fast
/// fallback poll; an editable five-field draft that is never written without review, conflict check, confirmation
/// and the administrator prompt; independent Play / Stop ping. Changing this instance's adapter never changes the
/// global monitoring selection.
/// </summary>
public sealed partial class IpInstanceViewModel : HostedModule, IDisposable
{
    public const string DefaultPingTarget = "1.1.1.1";
    public static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(1);

    private readonly IpInstanceServices _s;
    private readonly RefreshScheduler _scheduler = new();
    private readonly PingTracker _ping = new();
    private int _notified;
    private PendingRead? _pendingRead;
    private readonly InterfaceSelection _interfaces; // r2: this instance's adapter selection on the shared interface context
    private PulseProbeConsumer? _pingConsumer; // the shared Pulse Core consumer component (lease, cursor, states)
    private bool _pulseWaiting;
    private bool _reconfiguring;
    private bool _disposed;

    private NetworkAdapterInfo? _adapter;
    private Ipv4Snapshot? _snapshot;
    private LinkState _link = LinkState.Unknown;
    private AddressState _addressState = AddressState.None;
    private TimeSpan? _linkUpAt;
    private bool _awaitingAddress;
    private string? _lastAddress;
    private int _reconnections;

    private DockZone _zone = DockZone.Right;
    private bool _isExpanded;
    private bool _isBusy;
    private AdapterView _view = AdapterView.Active;
    private IReadOnlyList<NetworkAdapterInfo> _known = [];
    private IReadOnlyList<AdapterItem> _adapters = [];
    private AdapterItem? _selected;
    private bool _suppressSelection;

    private string _address = string.Empty;
    private string _mask = string.Empty;
    private string _gateway = string.Empty;
    private string _dns1 = string.Empty;
    private string _dns2 = string.Empty;
    private bool _dirty;
    private bool _follow = true; // clean draft that follows the current configuration (false after any user choice)
    private string? _draftSeenAt; // when the followed configuration was read (for the "not active now" note)
    private bool _loadingDraft;
    private string _draftNote = "Draft: reading the current configuration of this interface…";
    private IReadOnlyList<string> _draftErrors = [];
    private readonly HashSet<DraftField> _touched = [];
    private readonly Dictionary<DraftField, string?> _fieldErrors = new();
    private bool _draftValid;
    private string? _lastDhcpText;
    private (string Address, DateTimeOffset At)? _lastDhcpSeen;

    private string _linkText = "Not read yet";
    private string _stateText = Format.None;
    private string _actualText = Format.None;
    private string? _historyText;
    private string? _leaseText;
    private string? _statusText;
    private string _pingTarget = DefaultPingTarget;
    private string? _flushText;
    private string? _latencyText;

    /// <param name="instanceId">Stable instance id (layout).</param>
    /// <param name="adapterId">Interface GUID, or null (chosen by the user).</param>
    /// <param name="services">Shared services.</param>
    public IpInstanceViewModel(Guid instanceId, string? adapterId, IpInstanceServices services)
    {
        _s = services ?? throw new ArgumentNullException(nameof(services));
        InstanceId = instanceId;
        AdapterId = adapterId;
        _interfaces = (services.Interfaces ?? new InterfaceContext(services.Adapters, services.AllInterfaces, services.Clock)).CreateSelection(adapterId);

        ExpandCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
        ShowActiveCommand = new RelayCommand(() => View = AdapterView.Active);
        ShowInactiveCommand = new RelayCommand(() => View = AdapterView.IncludeInactive);
        ShowAllCommand = new RelayCommand(() => View = AdapterView.All);
        RefreshAdaptersCommand = new RelayCommand(() => LoadAdapters(_interfaces.Refresh())); // r5.1 UX-01: passive, selection kept

        ApplyCommand = new RelayCommand(Apply, () => CanWrite && _draftValid);
        PropertyChanged += OnSimpleEditSource; // r5.2.1: Simple inline editing follows the shared draft
        RestoreAddressCommand = new RelayCommand(() => RestoreField(DraftField.Address), () => CachedValue(DraftField.Address) is not null);
        RestoreMaskCommand = new RelayCommand(() => RestoreField(DraftField.Mask), () => CachedValue(DraftField.Mask) is not null);
        RestoreGatewayCommand = new RelayCommand(() => RestoreField(DraftField.Gateway), () => CachedValue(DraftField.Gateway) is not null);
        RestoreDns1Command = new RelayCommand(() => RestoreField(DraftField.Dns1), () => CachedValue(DraftField.Dns1) is not null);
        RestoreDns2Command = new RelayCommand(() => RestoreField(DraftField.Dns2), () => CachedValue(DraftField.Dns2) is not null);
        // Global loads stay enabled with an interface and explain when there is nothing to load; row loads are disabled instead.
        LoadDhcpCommand = new RelayCommand(LoadDhcp, () => _adapter is not null);
        LoadCurrentCommand = new RelayCommand(LoadCurrent, () => _adapter is not null);
        ResetCommand = new RelayCommand(ResetDraft);
        LoadCurrentFieldCommand = new RelayCommand<DraftField>(LoadCurrentField, f => CurrentValues()?.Get(f) is not null);
        WipeFieldCommand = new RelayCommand<DraftField>(WipeField, f => TextOf(f).Length > 0);
        RestoreFieldCommand = new RelayCommand<DraftField>(RestoreField, f => CachedValue(f) is not null);
        CopyFieldCommand = new RelayCommand<DraftField>(f => CopyRequested?.Invoke(this, TextOf(f)), f => TextOf(f).Length > 0);
        RenewCommand = new AsyncRelayCommand(() => RenewAsync(releaseFirst: false), () => CanRenew);
        ReleaseRenewCommand = new AsyncRelayCommand(() => RenewAsync(releaseFirst: true), () => CanRenew);
        ReturnToDhcpCommand = new RelayCommand(() => OpenOverlay(ConfigurationOverlayKind.ReturnToDhcp, Ipv4Target.Automatic), () => CanWrite);
        ToggleDhcpCommand = new RelayCommand(ToggleDhcp, () => CanWrite && IsDhcpKnown);
        RestorePreviousCommand = new RelayCommand(RestorePrevious, () => CanWrite && PreviousText is not null);
        FlushDnsCommand = new AsyncRelayCommand(FlushDnsAsync, () => _s.DnsFlush is { IsRunning: false });
        SaveConfigCommand = new RelayCommand(() => OpenProfiles());
        LoadConfigCommand = new RelayCommand(() => OpenProfiles());
        ManageProfilesCommand = new RelayCommand(() => OpenProfiles());
        PlayStopCommand = new RelayCommand(TogglePing, () => _s.Icmp is not null && _adapter is not null);

        if (_s.Notifier is not null)
        {
            _s.Notifier.Changed += OnWindowsChanged;
        }

        if (_s.DnsFlush is not null)
        {
            _s.DnsFlush.Completed += OnFlushCompleted;
        }

        LoadAdapters(_interfaces.ReadNow());
        if (adapterId is not null && _known.FirstOrDefault(a => Same(a.Id, adapterId)) is { } initial)
        {
            Bind(initial, announce: false);
        }
    }

    // ----- Identity and placement ---------------------------------------------------------------------------

    public Guid InstanceId { get; }

    /// <summary>Interface GUID shown by this instance (null until chosen).</summary>
    public string? AdapterId { get; private set; }

    public override string Id => "ip:" + InstanceId.ToString("N");

    public override string TypeId => WorkspaceLayout.IpConfigurationModuleId;

    /// <summary>Phase 6.2.2-a3: interface icon (RJ45, Wi-Fi, VPN / tunnel, virtual, generic) for the header and Pulse Dock.</summary>
    public string AdapterIconKey => AdapterIcons.IconKey(AdapterIcons.Classify(_adapter));

    /// <summary>Phase 6.2.2-a3: interface type in words ("Ethernet", "Wi-Fi"…), for tooltips and accessible names.</summary>
    public string AdapterTypeLabel => AdapterIcons.TypeLabel(AdapterIcons.Classify(_adapter));

    public override string Title => _adapter is null ? "IP Navigator" : "IP Navigator — " + _adapter.Name; // r5.3 display name

    public override DockZone Zone
    {
        get => _zone;
        set
        {
            SetProperty(ref _zone, value);
        }
    }

    /// <summary>Details section (collapsed by default).</summary>
    public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }

    public RelayCommand ExpandCommand { get; }

    /// <summary>The user picked an adapter another instance already shows: the application focuses that instance.</summary>
    public event EventHandler<string>? FocusOtherRequested;

    /// <summary>The view brings this instance into view and highlights it briefly (existing instance instead of a duplicate).</summary>
    public event EventHandler? AttentionRequested;

    public void RequestAttention() => AttentionRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Phase 6.3.1: header, selector + monitoring control and editor rows stay usable from 300 DIPs (a5 MinWidth); natural 420.</summary>
    protected override WidgetMetrics DeclaredMetrics => new(300, 180, 420, 260);

    /// <summary>r5.2: Simple (read the interface: its IPv4 and essentials) / Advanced (every editing and diagnostic tool).</summary>
    public override bool SupportsPresentationModes => true;

    // ----- r5.2 Simple view (read-only, from the last read of this interface; nothing is edited or sent) -----------

    /// <summary>The usable IPv4 address now, the self-assigned one, or a plain statement that there is none.</summary>
    public string SimpleAddress => _snapshot?.PrimaryAddress is { } p ? p.Address.ToString()
        : _snapshot?.Addresses.FirstOrDefault(a => a.IsAutomaticPrivate) is { } apipa ? apipa.Address.ToString()
        : _snapshot is null ? "—" : "No IPv4 address";

    /// <summary>How the address is obtained and the link speed ("DHCP · 1 Gbit/s").</summary>
    public string SimpleModeLine => _snapshot is null ? "Not read yet"
        : string.Join(" · ", new[]
        {
            _addressState switch
            {
                AddressState.Dhcp => "DHCP",
                AddressState.Static => "Static",
                AddressState.SelfAssigned => "Self-assigned (no DHCP lease)",
                AddressState.Waiting => "Waiting for DHCP",
                _ => Ipv4Diff.ModeText(_snapshot.AddressMode),
            },
            _snapshot.LinkSpeedBitsPerSecond is { } speed ? Format.LinkSpeed(speed) : null,
        }.Where(t => !string.IsNullOrEmpty(t)));

    /// <summary>Connected / disconnected / missing, in words.</summary>
    public string SimpleLinkState => _adapter is null ? "No interface" : _link switch
    {
        LinkState.Up => "Connected",
        LinkState.Down => "Disconnected",
        LinkState.Missing => "Not present",
        _ => "Reading…",
    };

    /// <summary>
    /// What the values are: current (link up, read now), last known (link down or interface gone: the last read is shown
    /// as such), or not available yet. Never presented as current when it is not.
    /// </summary>
    public string SimpleFreshness => _snapshot is null ? "Not available yet"
        : _link == LinkState.Up ? "Current"
        : _link == LinkState.Missing ? "Last known — the interface is not present"
        : "Last known — link down";

    /// <summary>The Simple values are current (styling: last-known values are dimmed).</summary>
    public bool IsSimpleCurrent => _snapshot is not null && _link == LinkState.Up;

    public string SimpleSubnet => _snapshot?.PrimaryAddress is { } p && p.SubnetMask is { } mask
        ? string.Create(CultureInfo.InvariantCulture, $"{mask} (/{p.PrefixLength})")
        : Format.None;

    public string SimpleGateway => _snapshot?.Gateway?.ToString() ?? Format.None;

    public string SimpleDns => DnsText;

    /// <summary>The instance's monitoring in one line, only while it runs (null otherwise).</summary>
    public string? SimpleMonitoring => IsPinging ? PingText : null;

    /// <summary>Copies a value shown in the Simple view (the view owns the clipboard).</summary>
    public RelayCommand<string> CopyValueCommand => _copyValue ??= new RelayCommand<string>(
        text => CopyRequested?.Invoke(this, text),
        text => !string.IsNullOrEmpty(text) && text != Format.None && text != "—");

    private RelayCommand<string>? _copyValue;

    /// <summary>r5.1 (UX-02): height follows the content (compact or details); no use for more than 420 DIPs of width.</summary>
    public override ModuleSizing Sizing { get; } = new(MaxContentWidth: 420);

    /// <summary>Docks this instance (if floating) and asks the workspace to move it to <paramref name="zone"/>.</summary>
    protected override void MoveToCore(DockZone zone)
    {
        IsFloating = false;
        RaiseMoveRequested(zone);
    }

    /// <summary>
    /// Phase 6.2.2: Close never interrupts a running Apply / Restore / Renew (refused with a status message) and never
    /// silently discards an edited draft (asks first).
    /// </summary>
    protected override bool TryPrepareClose()
    {
        if (IsBusy)
        {
            StatusText = "Close refused: a network change is running on this interface. Close it once the change has finished.";
            return false;
        }

        return !HasUnsavedDraft
               || _s.Confirm($"Close {Title}? The edited draft is not applied and will be lost (saved profiles are kept).");
    }

    // ----- Adapter selection (this instance only) -------------------------------------------------------------

    public AdapterView View
    {
        get => _view;
        set
        {
            if (SetProperty(ref _view, value))
            {
                _interfaces.IncludeAllInterfaces = value == AdapterView.All;
                LoadAdapters(_interfaces.ReadNow());
            }
        }
    }

    public IReadOnlyList<AdapterItem> Adapters { get => _adapters; private set => SetProperty(ref _adapters, value); }

    public AdapterItem? SelectedAdapter
    {
        get => _selected;
        set
        {
            var previous = _selected;
            if (!SetProperty(ref _selected, value) || _suppressSelection || value is null || Same(value.Info.Id, AdapterId))
            {
                return;
            }

            if (!_s.CanUseAdapter(value.Info.Id, Id))
            {
                FocusOtherRequested?.Invoke(this, value.Info.Id);
                RestoreSelection(previous);
                return;
            }

            if (HasUnsavedDraft && !_s.Confirm($"Discard the edited draft of {_adapter?.Name ?? "this instance"} and show {value.Info.Name}? The draft is not carried over to another interface."))
            {
                RestoreSelection(previous);
                return;
            }

            Bind(value.Info);
        }
    }

    public RelayCommand ShowActiveCommand { get; }

    public RelayCommand ShowInactiveCommand { get; }

    public RelayCommand ShowAllCommand { get; }

    /// <summary>r5.1 (UX-01): re-reads the interface list now (bounded, passive; never changes this instance's interface).</summary>
    public RelayCommand RefreshAdaptersCommand { get; }

    private void RestoreSelection(AdapterItem? previous)
    {
        _suppressSelection = true;
        try
        {
            SelectedAdapter = previous;
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    private void LoadAdapters(IReadOnlyList<NetworkAdapterInfo> adapters)
    {
        _known = adapters;
        if (_adapter is not null && adapters.FirstOrDefault(a => Same(a.Id, _adapter.Id)) is { } fresh)
        {
            _adapter = fresh;
        }

        var list = AdapterFilter.Apply(adapters, _view, AdapterId).ToList();
        if (_adapter is not null && list.All(a => !Same(a.Id, _adapter.Id)))
        {
            list.Insert(0, _adapter); // kept (shown as gone) — never replaced silently
        }

        var items = list.Select(AdapterItem.From).ToList();
        _suppressSelection = true;
        try
        {
            Adapters = items;
            SelectedAdapter = items.FirstOrDefault(i => Same(i.Info.Id, AdapterId));
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    /// <summary>Shows another interface: everything in flight for the previous one is discarded.</summary>
    private void Bind(NetworkAdapterInfo adapter, bool announce = true)
    {
        var now = _s.Clock.Elapsed;
        if (_overlay is { } open && !Same(open.AdapterId, adapter.Id))
        {
            open.MarkStale("This IP Navigator now shows another interface. Nothing was changed — close and try again.");
        }

        _adapter = adapter;
        AdapterId = adapter.Id;
        _interfaces.Select(adapter.Id); // this instance only (never the global selection)
        _scheduler.Rebind(now);
        ReleasePingLease(); // another interface: another measurement (nothing in flight is counted)
        _ping.Reset();
        _snapshot = null;
        _link = LinkState.Unknown;
        _addressState = AddressState.None;
        _linkUpAt = null;
        _awaitingAddress = false;
        _lastAddress = null;
        _reconnections = 0;
        _lastDhcpSeen = null;
        LastDhcpText = null;
        LeaseText = null;
        HistoryText = null;
        LatencyText = "Not measured yet (no Windows notification since this interface was selected)";
        StatusText = null;
        _follow = true; // never carried over from another interface: re-filled from this one's first read
        _draftSeenAt = null;
        ClearDraftFields("Draft: reading the current configuration of this interface…");

        LoadAdapters(_known);
        OnPropertyChanged(nameof(AdapterId));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(AdapterIconKey));
        OnPropertyChanged(nameof(AdapterTypeLabel));
        OnPropertyChanged(nameof(AdapterGuid));
        OnPropertyChanged(nameof(PreviousText));
        Display();
        RaiseCommands();
        if (announce)
        {
            _s.Log(Severity.Information, EventCategory.Network, $"IP Navigator instance now shows {adapter.Name} (global monitoring selection unchanged).");
        }
    }

    // ----- Live refresh -------------------------------------------------------------------------------------

    private sealed record PendingRead(long Generation, Ipv4Snapshot? Snapshot, TimeSpan Started, TimeSpan Finished, bool Failed = false, TimeSpan? NotifiedAt = null);


    private void OnWindowsChanged(object? sender, EventArgs e) => Interlocked.Exchange(ref _notified, 1);

    /// <summary>A Windows change notification (also called directly by tests).</summary>
    public void NotifyChanged() => Interlocked.Exchange(ref _notified, 1);

    /// <summary>Called on every UI tick (10 Hz). Never blocks: reads run in the background, one at a time.</summary>
    public void Tick()
    {
        if (_disposed)
        {
            return;
        }

        var now = _s.Clock.Elapsed;
        if (Interlocked.Exchange(ref _notified, 0) == 1)
        {
            _scheduler.Notify(now);
            _interfaces.Context.Invalidate(); // adapters may have appeared or gone
        }

        // r2: the shared interface context reads the lists (bounded rate, one read for every instance); this instance
        // takes each newer read once.
        if (_interfaces.Poll() is { } adapters)
        {
            LoadAdapters(adapters);
        }

        if (Interlocked.Exchange(ref _pendingRead, null) is { } read && _scheduler.Complete(read.Generation))
        {
            Apply(read, now);
        }

        if (AdapterId is { } id && _s.Reader is { } reader && _scheduler.TryStart(now, out var generation))
        {
            var started = now;
            var clock = _s.Clock;
            var notifiedAt = _scheduler.ConsumeNotification(); // measured once: the first read after the event
            _ = Task.Run(() =>
            {
                Ipv4Snapshot? snapshot = null;
                var failed = false;
                try
                {
                    snapshot = reader.Read(id);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
                {
                    failed = true; // a failed read is not "interface missing": the previous state is kept
                }
                finally
                {
                    _pendingRead = new PendingRead(generation, snapshot, started, clock.Elapsed, failed, notifiedAt);
                }
            });
        }

        TickPing(now);
        if (_awaitingAddress || _addressState is AddressState.Waiting)
        {
            Display(); // elapsed "waiting for IPv4" time
        }
    }

    private void Apply(PendingRead read, TimeSpan now)
    {
        if (read.Failed)
        {
            StatusText = "The last read of this interface failed; the values shown are from the previous read.";
            return;
        }

        var snapshot = read.Snapshot;
        var wall = _s.Time.GetUtcNow();
        var link = Ipv4Status.LinkOf(snapshot);
        var state = Ipv4Status.AddressOf(snapshot);
        var address = snapshot?.PrimaryAddress?.Address.ToString();

        if (_link == LinkState.Up && link != LinkState.Up)
        {
            HistoryText = _lastAddress is null
                ? $"Link lost at {Format.LocalTime(wall)}."
                : $"Last address {_lastAddress} — link lost at {Format.LocalTime(wall)}: not usable now.";
            _ping.Reset();
            _awaitingAddress = false;
            _s.Log(Severity.Warning, EventCategory.Network, $"{_adapter?.Name}: link down" + (_lastAddress is null ? "." : $" (last address {_lastAddress})."));
        }

        if (_link == LinkState.Down && link == LinkState.Up)
        {
            // A real reconnection observed by EVA Pulse (not the first read): the time to the next address is measured from here.
            _linkUpAt = now;
            _awaitingAddress = true;
            _reconnections++;
            _s.Log(Severity.Information, EventCategory.Network, $"{_adapter?.Name}: link up (reconnection #{_reconnections}).");
        }

        if (link == LinkState.Up && state is AddressState.Waiting or AddressState.SelfAssigned)
        {
            _scheduler.KeepFast(now);
        }

        if (state is AddressState.Dhcp or AddressState.Static && address is not null && (_awaitingAddress || address != _lastAddress))
        {
            var after = _awaitingAddress && _linkUpAt is { } up ? $", {IpText.Seconds(now - up)} after EVA Pulse saw the link come up" : string.Empty;
            LeaseText = $"{(state == AddressState.Dhcp ? "Current DHCP lease" : "Current static address")} {address} seen at {Format.LocalTime(wall)}{after}.";
            if (state == AddressState.Dhcp)
            {
                _lastDhcpSeen = (address, wall);
            }
            if (_lastAddress is not null && address != _lastAddress)
            {
                _s.Log(Severity.Information, EventCategory.Network, $"{_adapter?.Name}: IPv4 {_lastAddress} → {address}.");
            }

            _awaitingAddress = false;
            _lastAddress = address;
            HistoryText = null;
        }

        // Latency: first display after a Windows notification, measured once per event (polls never overwrite it).
        if (read.NotifiedAt is { } notified)
        {
            LatencyText = $"Notification → display {IpText.Milliseconds(now - notified)} (read {IpText.Milliseconds(read.Finished - read.Started)}), at {Format.LocalTime(wall)}";
        }

        _link = link;
        _addressState = state;
        _snapshot = snapshot;
        if (_overlay is { IsApplying: false, IsDone: false } open && !_reconfiguring
            && !string.Equals(open.Base.Fingerprint(), snapshot?.Fingerprint(), StringComparison.Ordinal))
        {
            open.MarkStale("The interface configuration changed. Nothing was changed — close and try again.");
        }

        LastDhcpText = state != AddressState.Dhcp && _lastDhcpSeen is { } seen
            ? $"Last DHCP lease observed: {seen.Address} at {Format.LocalTime(seen.At)} — history, not the current configuration."
            : null;
        if (state != AddressState.Dhcp && state != AddressState.Static)
        {
            LeaseText = null;
        }

        // DHCP cache (this interface only) and clean-draft refresh.
        if (Ipv4Status.CurrentLease(snapshot) is { } lease && AdapterId is { } adapterId)
        {
            var entry = new DhcpCacheEntry(adapterId, lease, wall);
            if (_s.Book.SetCachedLease(entry))
            {
                _s.SaveBook();
            }
        }

        SyncDraft(state, wall);
        Display();
        Revalidate(); // cross-field rules depend on the current configuration
        RaiseCommands();
    }

    // ----- Displayed state ----------------------------------------------------------------------------------

    /// <summary>Link line: "Link up · 1 Gbit/s", "Link down", "Interface not found".</summary>
    public string LinkText { get => _linkText; private set => SetProperty(ref _linkText, value); }

    /// <summary>Address state: "DHCP lease", "Waiting for IPv4 (DHCP) · 3.4 s", "Self-assigned (169.254) — no DHCP answer".</summary>
    public string StateText { get => _stateText; private set => SetProperty(ref _stateText, value); }

    /// <summary>The actual configuration now (separate from the draft): "192.168.77.37/24 · gw 192.168.77.1".</summary>
    public string ActualText { get => _actualText; private set => SetProperty(ref _actualText, value); }

    /// <summary>Previous address after a disconnection (never shown as current).</summary>
    public string? HistoryText { get => _historyText; private set => SetProperty(ref _historyText, value); }

    /// <summary>"DHCP address 192.168.77.37 seen at 14:02:11, 2.3 s after EVA Pulse saw the link come up."</summary>
    public string? LeaseText { get => _leaseText; private set => SetProperty(ref _leaseText, value); }

    /// <summary>Last DHCP lease seen by this instance while the interface is now static / waiting / down (history only).</summary>
    public string? LastDhcpText { get => _lastDhcpText; private set => SetProperty(ref _lastDhcpText, value); }

    public string? StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }

    public string? LatencyText { get => _latencyText; private set => SetProperty(ref _latencyText, value); }

    public LinkState Link => _link;

    public AddressState AddressState => _addressState;

    public Ipv4Snapshot? Snapshot => _snapshot;

    public NetworkAdapterInfo? Adapter => _adapter;

    public string AdapterGuid => AdapterId ?? Format.None;

    public string ModeText => Ipv4Diff.ModeText(_snapshot?.AddressMode ?? Ipv4Mode.Unknown) + " · DNS " + Ipv4Diff.ModeText(_snapshot?.DnsMode ?? Ipv4Mode.Unknown).ToLowerInvariant();

    public string DhcpServerText => _snapshot?.DhcpServer?.ToString() ?? _snapshot?.RecordedLease?.Server?.ToString() ?? Format.None;

    public string LeaseObtainedText => LeaseTime(l => l.ObtainedUtc);

    public string LeaseExpiresText => LeaseTime(l => l.ExpiresUtc);

    public string LeaseRemainingText => CurrentLease()?.ExpiresUtc is { } expires ? IpText.Remaining(expires, _s.Time.GetUtcNow()) : Format.None;

    public string MacText => _snapshot?.MacAddress ?? _adapter?.MacAddress ?? Format.None;

    public string LinkSpeedText => Format.LinkSpeed(_snapshot?.LinkSpeedBitsPerSecond ?? _adapter?.LinkSpeedBitsPerSecond);

    public string Ipv6Text => _snapshot is null || _snapshot.IPv6Addresses.Count == 0 ? Format.None
        : string.Join("\n", _snapshot.IPv6Addresses.Select(a => a + (a.IsIPv6LinkLocal ? " (link-local)" : string.Empty)));

    public string ExtraAddressesText => _snapshot is null || _snapshot.Addresses.Count <= 1 ? Format.None
        : string.Join(", ", _snapshot.Addresses.Where(a => !ReferenceEquals(a, _snapshot.PrimaryAddress)).Select(a => a.ToString()));

    public string DnsText => _snapshot is null || _snapshot.DnsServers.Count == 0 ? Format.None : string.Join(", ", _snapshot.DnsServers);

    public string DriverText => _snapshot?.Driver is { } d
        ? string.Join(" · ", new[] { d.Provider, d.Version is null ? null : "v" + d.Version, d.Date }.Where(x => !string.IsNullOrWhiteSpace(x)))
        : Format.None;

    /// <summary>VLAN configured in the adapter driver (local setting), never inferred and not the switch port's VLAN.</summary>
    public string VlanText => _snapshot?.Driver?.ConfiguredVlanId is { } vlan
        ? string.Create(CultureInfo.InvariantCulture, $"{vlan} (configured in the adapter driver; not the switch port VLAN)")
        : "Not configured on this adapter (EVA Pulse does not detect the switch port VLAN)";

    public string? BlockerText => _snapshot?.Blockers() is { Count: > 0 } blockers ? string.Join(" ", blockers) : null;

    public string? PreviousText => _s.Book.PreviousOf(AdapterId) is { } previous
        ? $"Configuration before the last change ({Format.LocalTime(previous.SavedUtc)}) can be restored."
        : null;

    public string ReconnectionsText => _reconnections.ToString(CultureInfo.InvariantCulture);

    private DhcpLease? CurrentLease() => Ipv4Status.CurrentLease(_snapshot);

    private string LeaseTime(Func<DhcpLease, DateTimeOffset?> pick) =>
        CurrentLease() is { } lease && pick(lease) is { } time ? $"{Format.LocalTime(time)} {time.ToLocalTime():yyyy-MM-dd}" : Format.None;

    private (MonitoringRunState State, bool Specific)? _shownMonitor;

    private void Display()
    {
        // Phase 6.2.2-a5: the monitoring status also depends on the link / address / route of this interface.
        if (_shownMonitor != (MonitorState, IsInterfaceSpecific))
        {
            RaisePing();
        }

        var now = _s.Clock.Elapsed;
        var c = CultureInfo.InvariantCulture;
        LinkText = _adapter is null ? "No interface selected" : _link switch
        {
            LinkState.Up => "Link up" + (_snapshot?.LinkSpeedBitsPerSecond is { } speed ? " · " + Format.LinkSpeed(speed) : string.Empty),
            LinkState.Down => "Link down (cable unplugged or not associated)",
            LinkState.Missing => "Interface not found (removed or disabled)",
            _ => "Reading…",
        };
        StateText = _addressState switch
        {
            AddressState.Waiting => "Waiting for IPv4 (DHCP)" + (_linkUpAt is { } up ? " · " + IpText.Seconds(now - up) + " since link up" : string.Empty),
            AddressState.SelfAssigned => "Self-assigned 169.254.x.x — no usable DHCP lease",
            AddressState.Dhcp => "DHCP lease in use",
            AddressState.Static => "Static address",
            AddressState.Unknown => "No usable IPv4",
            _ => _link == LinkState.Down ? "No address while the link is down" : Format.None,
        };
        ActualText = _snapshot?.PrimaryAddress is { } primary && _link == LinkState.Up
            ? string.Create(c, $"{primary}{(_snapshot.Gateway is { } g ? " · gw " + g : " · no gateway")}")
            : _snapshot?.Addresses.FirstOrDefault(a => a.IsAutomaticPrivate) is { } apipa && _link == LinkState.Up ? apipa + " (self-assigned)" : Format.None;

        foreach (var name in DetailNames)
        {
            OnPropertyChanged(name);
        }
    }

    private static readonly string[] DetailNames =
    [
        nameof(ModeText), nameof(DhcpServerText), nameof(LeaseObtainedText), nameof(LeaseExpiresText), nameof(LeaseRemainingText),
        nameof(MacText), nameof(LinkSpeedText), nameof(Ipv6Text), nameof(ExtraAddressesText), nameof(DnsText), nameof(DriverText),
        nameof(VlanText), nameof(BlockerText), nameof(PreviousText), nameof(ReconnectionsText), nameof(Link), nameof(AddressState),
        nameof(SimpleAddress), nameof(SimpleModeLine), nameof(SimpleLinkState), nameof(SimpleFreshness), nameof(IsSimpleCurrent),
        nameof(SimpleSubnet), nameof(SimpleGateway), nameof(SimpleDns), nameof(SimpleMonitoring),
        nameof(IsDhcp), nameof(IsDhcpKnown), nameof(DhcpSwitchToolTip),
    ];

    // ----- Draft (five editable fields) -----------------------------------------------------------------------

    public string AddressText { get => _address; set => SetDraft(ref _address, value); }

    public string MaskText { get => _mask; set => SetDraft(ref _mask, value); }

    public string GatewayText { get => _gateway; set => SetDraft(ref _gateway, value); }

    public string Dns1Text { get => _dns1; set => SetDraft(ref _dns1, value); }

    public string Dns2Text { get => _dns2; set => SetDraft(ref _dns2, value); }

    /// <summary>The draft differs from what was loaded: new DHCP data never overwrites it.</summary>
    public bool IsDirty { get => _dirty; private set => SetProperty(ref _dirty, value); }

    /// <summary>Where the draft comes from ("from the DHCP lease seen at 14:02:11", "edited — not applied", "cleared").</summary>
    public string DraftNote { get => _draftNote; private set => SetProperty(ref _draftNote, value); }

    public IReadOnlyList<string> DraftErrors { get => _draftErrors; private set => SetProperty(ref _draftErrors, value); }

    /// <summary>The view selects the last octet of the address field.</summary>
    public event EventHandler? FocusLastOctetRequested;

    public RelayCommand LoadDhcpCommand { get; }

    public RelayCommand ResetCommand { get; }

    private void SetDraft(ref string field, string? value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (SetProperty(ref field, value ?? string.Empty, name) && !_loadingDraft)
        {
            IsDirty = true;
            _follow = false;
            DraftNote = "Draft edited — not applied";
            Revalidate();
        }
    }

    /// <summary>The draft differs from the automatic fill (edited, cleared, or explicitly loaded from DHCP history / a profile).</summary>
    public bool HasUnsavedDraft => _dirty || (!_follow && !IsBlankDraft);

    /// <summary>The draft follows the current configuration of this interface (clean, automatic).</summary>
    public bool FollowsCurrent => _follow;

    private bool IsBlankDraft => DraftNow() == DraftValues.Blank;

    private DraftValues DraftNow() => new(_address, _mask, _gateway, _dns1, _dns2);

    public RelayCommand LoadCurrentCommand { get; }

    public RelayCommand<DraftField> LoadCurrentFieldCommand { get; }

    public RelayCommand<DraftField> WipeFieldCommand { get; }

    public RelayCommand<DraftField> RestoreFieldCommand { get; }

    public RelayCommand<DraftField> CopyFieldCommand { get; }

    /// <summary>The view puts this text on the clipboard.</summary>
    public event EventHandler<string>? CopyRequested;

    /// <summary>
    /// The configuration Windows reports as active now (static or DHCP, link up, usable address), as draft values;
    /// null while disconnected, waiting, self-assigned or not read yet. Never filled from the DHCP history.
    /// </summary>
    public DraftValues? CurrentValues()
    {
        if (_snapshot is not { } snap || _link != LinkState.Up || _addressState is not (AddressState.Dhcp or AddressState.Static)
            || snap.PrimaryAddress is not { } primary)
        {
            return null;
        }

        var dns = snap.DnsMode == Ipv4Mode.Static && snap.StaticDnsServers.Count > 0 ? snap.StaticDnsServers : snap.DnsServers;
        return DraftValues.From(primary.Address, primary.PrefixLength, snap.Gateway, dns);
    }

    private static string DraftFromCache(DhcpCacheEntry entry, bool current) =>
        $"Draft from the DHCP lease seen at {Format.LocalTime(entry.ObservedUtc)}"
        + (current ? " (current lease)" : " — history, not active now")
        + (entry.IsStale(DateTimeOffset.UtcNow) ? " (old — may be stale)" : string.Empty);

    /// <summary>
    /// Automatic fill of a clean draft after each read: the current configuration (static or DHCP) as soon as it is
    /// usable; otherwise, only for an empty draft, this adapter's last DHCP lease clearly marked as history.
    /// Never touches an edited, cleared or explicitly loaded draft.
    /// </summary>
    private void SyncDraft(AddressState state, DateTimeOffset wall)
    {
        if (!_follow)
        {
            return;
        }

        if (CurrentValues() is { } current)
        {
            if (current != DraftNow())
            {
                _draftSeenAt = Format.LocalTime(wall);
                LoadValues(current, $"Draft from the current {(state == AddressState.Dhcp ? "DHCP lease" : "static configuration")} read at {_draftSeenAt} — not applied", follow: true);
            }

            return;
        }

        if (IsBlankDraft && _s.Book.CachedLease(AdapterId) is { } cached)
        {
            _draftSeenAt = null;
            LoadValues(DraftValues.FromLease(cached.Lease), DraftFromCache(cached, current: false), follow: true);
            return;
        }

        var why = _link switch
        {
            LinkState.Down => "link down",
            LinkState.Missing => "interface not found",
            _ => state switch
            {
                AddressState.Waiting => "waiting for an address",
                AddressState.SelfAssigned => "self-assigned address, no usable lease",
                _ => "no usable IPv4 configuration",
            },
        };
        DraftNote = IsBlankDraft
            ? $"Draft empty: {why}, and no DHCP history for this adapter"
            : _draftSeenAt is { } seen
                ? $"Draft from the configuration seen at {seen} — not active now ({why})"
                : DraftNote;
    }

    private void LoadValues(DraftValues values, string note, bool follow)
    {
        _loadingDraft = true;
        try
        {
            AddressText = values.Address;
            MaskText = values.Mask;
            GatewayText = values.Gateway;
            Dns1Text = values.Dns1;
            Dns2Text = values.Dns2;
        }
        finally
        {
            _loadingDraft = false;
        }

        IsDirty = false;
        _follow = follow;
        DraftNote = note;
        _touched.Clear();
        Revalidate();
    }

    private void ClearDraftFields(string note)
    {
        LoadValues(DraftValues.Blank, note, _follow);
    }

    /// <summary>Load current: the configuration active now, all five rows; the draft follows it again. Nothing is written.</summary>
    public void LoadCurrent()
    {
        if (CurrentValues() is not { } current)
        {
            StatusText = "No usable IPv4 configuration on this interface now: nothing to load.";
            return;
        }

        _draftSeenAt = Format.LocalTime(_s.Time.GetUtcNow());
        LoadValues(current, $"Draft from the current {(_addressState == AddressState.Dhcp ? "DHCP lease" : "static configuration")} read at {_draftSeenAt} — not applied", follow: true);
        FocusLastOctetRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Load DHCP: this interface's last DHCP lease into the draft (kept until changed by the user). Changes nothing on Windows.</summary>
    public void LoadDhcp()
    {
        if (_s.Book.CachedLease(AdapterId) is not { } cached)
        {
            StatusText = "No DHCP data seen on this interface yet: nothing to load.";
            return;
        }

        var isCurrent = _addressState == AddressState.Dhcp && _link == LinkState.Up && Ipv4Status.CurrentLease(_snapshot)?.Address.Equals(cached.Lease.Address) == true;
        LoadValues(DraftValues.FromLease(cached.Lease), DraftFromCache(cached, isCurrent), follow: false);
        FocusLastOctetRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Clear all: empties the five rows only (Windows is not changed). The blank draft is not refilled automatically.</summary>
    public void ResetDraft()
    {
        _follow = false;
        ClearDraftFields("Draft cleared — nothing changed on Windows (Load current or Load DHCP to refill)");
    }

    /// <summary>One row from the configuration active now (draft only).</summary>
    /// <param name="field">Row.</param>
    public void LoadCurrentField(DraftField field)
    {
        if (CurrentValues()?.Get(field) is not { } value)
        {
            return;
        }

        SetField(field, value);
        if (field == DraftField.Address)
        {
            FocusLastOctetRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Empties one row (draft only). Its "Required" message waits until the user leaves that row again.</summary>
    /// <param name="field">Row.</param>
    public void WipeField(DraftField field)
    {
        SetField(field, string.Empty);
        if (_touched.Remove(field))
        {
            Revalidate();
        }
    }

    private void SetField(DraftField field, string value)
    {
        switch (field)
        {
            case DraftField.Address: AddressText = value; break;
            case DraftField.Mask: MaskText = value; break;
            case DraftField.Gateway: GatewayText = value; break;
            case DraftField.Dns1: Dns1Text = value; break;
            default: Dns2Text = value; break;
        }
    }

    /// <summary>Loads a profile into the draft (nothing is written).</summary>
    /// <param name="profile">Profile.</param>
    public void LoadProfile(IpProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.Target is not { AddressMode: Ipv4Mode.Static, Address: { } address } t)
        {
            StatusText = $"Profile \"{profile.Name}\" uses DHCP: use Return to DHCP instead (the draft holds a static configuration).";
            return;
        }

        _loadingDraft = true;
        try
        {
            AddressText = address.ToString();
            MaskText = Ipv4Math.Mask(t.PrefixLength).ToString();
            GatewayText = t.Gateway?.ToString() ?? string.Empty;
            Dns1Text = t.DnsServers.Count > 0 ? t.DnsServers[0].ToString() : string.Empty;
            Dns2Text = t.DnsServers.Count > 1 ? t.DnsServers[1].ToString() : string.Empty;
        }
        finally
        {
            _loadingDraft = false;
        }

        IsDirty = true; // a loaded profile is the user's choice: new DHCP data must not overwrite it
        _follow = false;
        DraftNote = $"Draft from profile \"{profile.Name}\" — not applied";
        _touched.Clear();
        Revalidate();
    }

    /// <summary>
    /// The draft as a static target. Extra DNS servers configured beyond DNS 2 are kept (removal only through the full
    /// editor, explicitly). Null with <see cref="DraftErrors"/> when a field does not parse.
    /// </summary>
    public Ipv4Target? DraftTarget()
    {
        var errors = new List<string>();
        if (!Ipv4Math.TryParseAddress(_address, out var address))
        {
            errors.Add("IPv4: four numbers 0–255 separated by dots.");
        }

        if (!Ipv4Math.TryParsePrefix(_mask, out var prefix) || prefix < 1)
        {
            errors.Add("Mask: e.g. 255.255.255.0 or /24 (contiguous).");
        }

        IPAddress? gateway = null;
        if (!string.IsNullOrWhiteSpace(_gateway))
        {
            if (Ipv4Math.TryParseAddress(_gateway, out var g))
            {
                gateway = g;
            }
            else
            {
                errors.Add("Gateway: an IPv4 address, or empty for none.");
            }
        }

        var dns = new List<IPAddress>();
        foreach (var (text, label) in new[] { (_dns1, "DNS 1"), (_dns2, "DNS 2") })
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            if (Ipv4Math.TryParseAddress(text, out var d))
            {
                dns.Add(d);
            }
            else
            {
                errors.Add($"{label}: an IPv4 address, or empty.");
            }
        }

        if (_snapshot is { DnsMode: Ipv4Mode.Static } current)
        {
            dns.AddRange(current.StaticDnsServers.Skip(2).Where(extra => !dns.Contains(extra)));
        }

        return errors.Count > 0
            ? null
            : new Ipv4Target
            {
                AddressMode = Ipv4Mode.Static,
                Address = address,
                PrefixLength = prefix,
                Gateway = gateway,
                GatewayMetric = _snapshot?.AddressMode == Ipv4Mode.Static ? _snapshot.GatewayMetric : null,
                DnsMode = Ipv4Mode.Static,
                DnsServers = dns,
            };
    }

    // ----- Field validation (shown at the right time) ---------------------------------------------------------

    public string? AddressError => Shown(DraftField.Address);

    public string? MaskError => Shown(DraftField.Mask);

    public string? GatewayError => Shown(DraftField.Gateway);

    public string? Dns1Error => Shown(DraftField.Dns1);

    public string? Dns2Error => Shown(DraftField.Dns2);

    /// <summary>The draft parses and passes the Core validator: Apply can open the review.</summary>
    public bool DraftValid => _draftValid;

    /// <summary>The user left a field: its error (if any) is shown from now on.</summary>
    /// <param name="field">Field.</param>
    public void Touch(DraftField field)
    {
        if (_touched.Add(field))
        {
            Revalidate();
        }
    }

    public string TextOf(DraftField field) => field switch
    {
        DraftField.Address => _address,
        DraftField.Mask => _mask,
        DraftField.Gateway => _gateway,
        DraftField.Dns1 => _dns1,
        _ => _dns2,
    };

    /// <summary>A field's error is shown once the user left it, or as soon as its four parts are typed — never on a fresh or reset draft.</summary>
    private string? Shown(DraftField field) =>
        _fieldErrors.TryGetValue(field, out var error) && error is not null
        && (error == Ipv4Octets.Required
            ? _touched.Contains(field) && _dirty // an empty row is only "Required" once the user edits and leaves it
            : _touched.Contains(field) || Ipv4Octets.IsComplete(TextOf(field)))
            ? error
            : null;

    private void Revalidate()
    {
        foreach (var field in Enum.GetValues<DraftField>())
        {
            _fieldErrors[field] = Ipv4Octets.FieldProblem(field, TextOf(field));
        }

        var shown = Enum.GetValues<DraftField>().Select(Shown).OfType<string>().Distinct().ToList();
        var cross = new List<string>();
        var parsed = _fieldErrors.Values.All(e => e is null) ? DraftTarget() : null;
        if (parsed is not null && _snapshot is not null)
        {
            cross.AddRange(Ipv4Validator.Validate(parsed, _snapshot).Errors);
        }

        _draftValid = parsed is not null && cross.Count == 0;

        // Cross-field errors only once the user is actually editing (not after an automatic fill or a Reset).
        DraftErrors = _touched.Count > 0 || _dirty ? shown.Concat(cross).ToList() : shown;
        OnPropertyChanged(nameof(AddressError));
        OnPropertyChanged(nameof(MaskError));
        OnPropertyChanged(nameof(GatewayError));
        OnPropertyChanged(nameof(Dns1Error));
        OnPropertyChanged(nameof(Dns2Error));
        OnPropertyChanged(nameof(DraftValid));
        OnPropertyChanged(nameof(HasUnsavedDraft));
        OnPropertyChanged(nameof(FollowsCurrent));
        ApplyCommand?.RaiseCanExecuteChanged();
        WipeFieldCommand?.RaiseCanExecuteChanged();
        CopyFieldCommand?.RaiseCanExecuteChanged();
    }

    // ----- Per-field restore (draft only) ---------------------------------------------------------------------

    public RelayCommand RestoreAddressCommand { get; }

    public RelayCommand RestoreMaskCommand { get; }

    public RelayCommand RestoreGatewayCommand { get; }

    public RelayCommand RestoreDns1Command { get; }

    public RelayCommand RestoreDns2Command { get; }

    /// <summary>The field's value in this adapter's last DHCP data, or null (nothing cached / no value).</summary>
    /// <param name="field">Field.</param>
    public string? CachedValue(DraftField field)
    {
        if (_s.Book.CachedLease(AdapterId)?.Lease is not { } lease)
        {
            return null;
        }

        return field switch
        {
            DraftField.Address => lease.Address.ToString(),
            DraftField.Mask => Ipv4Math.Mask(lease.PrefixLength).ToString(),
            DraftField.Gateway => lease.Gateway?.ToString(),
            DraftField.Dns1 => lease.DnsServers.Count > 0 ? lease.DnsServers[0].ToString() : null,
            _ => lease.DnsServers.Count > 1 ? lease.DnsServers[1].ToString() : null,
        };
    }

    /// <summary>Puts one field back to the last DHCP value (the draft only; Windows is not changed).</summary>
    /// <param name="field">Field.</param>
    public void RestoreField(DraftField field)
    {
        if (CachedValue(field) is not { } value)
        {
            return;
        }

        SetField(field, value);
        if (field == DraftField.Address)
        {
            FocusLastOctetRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RaiseRestore()
    {
        RestoreAddressCommand.RaiseCanExecuteChanged();
        RestoreMaskCommand.RaiseCanExecuteChanged();
        RestoreGatewayCommand.RaiseCanExecuteChanged();
        RestoreDns1Command.RaiseCanExecuteChanged();
        RestoreDns2Command.RaiseCanExecuteChanged();
        RestoreFieldCommand.RaiseCanExecuteChanged();
        LoadCurrentFieldCommand.RaiseCanExecuteChanged();
        LoadCurrentCommand.RaiseCanExecuteChanged();
        LoadDhcpCommand.RaiseCanExecuteChanged();
    }

    // ----- Writes (review, conflict check, confirmation, administrator prompt) ---------------------------------

    public bool CanWrite => _s.Writer is not null && _adapter is not null && _snapshot is not null && !_isBusy && !_reconfiguring;

    public bool CanRenew => _s.Dhcp is not null && _adapter is not null && _snapshot?.AddressMode == Ipv4Mode.Automatic && !_isBusy;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RaiseCommands();
            }
        }
    }

    public RelayCommand ApplyCommand { get; }

    public AsyncRelayCommand RenewCommand { get; }

    public AsyncRelayCommand ReleaseRenewCommand { get; }

    public RelayCommand ReturnToDhcpCommand { get; }

    // ----- r5.4.3: DHCP switch (one click: DHCP → fixed keeps the address received, fixed → DHCP) -------------------

    /// <summary>The interface's address is assigned by DHCP (Windows "obtain an IP address automatically").</summary>
    public bool IsDhcp => _snapshot?.AddressMode == Ipv4Mode.Automatic;

    /// <summary>The current mode is known (DHCP or fixed): the switch can act.</summary>
    public bool IsDhcpKnown => _snapshot?.AddressMode is Ipv4Mode.Automatic or Ipv4Mode.Static;

    public string DhcpSwitchToolTip => _snapshot?.AddressMode switch
    {
        Ipv4Mode.Automatic => "DHCP is on. Click to switch to a fixed IP that keeps the address, mask, gateway and DNS received from DHCP.",
        Ipv4Mode.Static => "DHCP is off (fixed IP). Click to switch back to DHCP.",
        _ => "The IPv4 mode of this interface is not known yet.",
    };

    /// <summary>
    /// DHCP on → opens the review of a fixed configuration holding exactly what DHCP gave (address, prefix, gateway,
    /// DNS; a self-assigned or missing address is never copied — the editor then opens on the draft to complete it).
    /// Fixed → opens the review of "Return to DHCP". Nothing is written without the usual confirmation.
    /// </summary>
    public void ToggleDhcp()
    {
        if (_snapshot is not { } current || !CanWrite)
        {
            return;
        }

        if (current.AddressMode == Ipv4Mode.Static)
        {
            OpenOverlay(ConfigurationOverlayKind.ReturnToDhcp, Ipv4Target.Automatic);
            return;
        }

        if (current.AddressMode != Ipv4Mode.Automatic)
        {
            return;
        }

        // r5.4.4: only a current, usable lease is frozen (never 169.254, missing or stale values); otherwise the editor
        // opens on the draft so the address can be entered.
        var fresh = _s.Reader?.Read(AdapterId!) ?? current;
        var draft = Ipv4Target.StaticDraftFrom(fresh, out _);
        if (Ipv4Status.CurrentLease(fresh) is null || draft.Address is null)
        {
            OpenEditor(Ipv4EditorKind.Edit, draft, startAtReview: false);
            return;
        }

        OpenOverlay(ConfigurationOverlayKind.Freeze, draft);
    }

    // ----- r5.4.4: Configuration Overlay -------------------------------------------------------------------------

    private ConfigurationOverlayViewModel? _overlay;

    /// <summary>The open overlay of this instance (one at a time per instance), or null.</summary>
    public ConfigurationOverlayViewModel? Overlay
    {
        get => _overlay;
        private set
        {
            if (SetProperty(ref _overlay, value))
            {
                OnPropertyChanged(nameof(IsDhcpPending));
            }
        }
    }

    /// <summary>A DHCP on / off change is pending in the overlay: the switch still shows the actual mode, marked pending.</summary>
    public bool IsDhcpPending => _overlay is { Kind: ConfigurationOverlayKind.Freeze or ConfigurationOverlayKind.ReturnToDhcp, IsDone: false };

    /// <summary>A view of this instance shows the overlay anchored to itself (and sets Handled).</summary>
    public event EventHandler<OverlayRequestEventArgs>? OverlayRequested;

    /// <summary>Opens the concise overlay for a validated change of this instance's interface (fresh read).</summary>
    public ConfigurationOverlayViewModel? OpenOverlay(ConfigurationOverlayKind kind, Ipv4Target target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (_adapter is not { } adapter || AdapterId is not { } adapterId || _s.Writer is null)
        {
            return null;
        }

        var current = _s.Reader?.Read(adapterId) ?? _snapshot;
        if (current is null)
        {
            StatusText = "The current configuration could not be read: nothing can be changed.";
            return null;
        }

        _overlay?.Cancel();
        var reader = _s.Reader;
        var overlay = new ConfigurationOverlayViewModel(adapter, current, kind, target, ApplyChangeAsync,
            () => reader is null ? _snapshot : reader.Read(adapterId), _s.Availability);
        overlay.CloseRequested += OnOverlayClosed;
        overlay.Completed += OnOverlayCompleted;
        Overlay = overlay;
        var request = new OverlayRequestEventArgs(overlay);
        OverlayRequested?.Invoke(this, request);
        if (!request.Handled && OverlayRequested is not null)
        {
            overlay.Dismiss(); // no visible view of this instance: nothing is opened elsewhere
            StatusText = "Show this IP Navigator to change its configuration.";
            return null;
        }

        return overlay;
    }

    private void OnOverlayClosed(object? sender, EventArgs e)
    {
        if (sender is ConfigurationOverlayViewModel closed)
        {
            closed.CloseRequested -= OnOverlayClosed;
            closed.Completed -= OnOverlayCompleted;
            if (ReferenceEquals(_overlay, closed))
            {
                Overlay = null;
            }
        }
    }

    private void OnOverlayCompleted(object? sender, bool applied)
    {
        if (sender is ConfigurationOverlayViewModel done && applied)
        {
            StatusText = $"{Format.LocalTime(_s.Time.GetUtcNow())} — ✔ {done.SuccessText}";
            OnOverlayClosed(done, EventArgs.Empty);
        }
    }

    public RelayCommand ToggleDhcpCommand { get; }

    public RelayCommand RestorePreviousCommand { get; }

    /// <summary>The view shows the review / editor dialog.</summary>
    public event EventHandler<Ipv4EditViewModel>? EditorRequested;

    private void Apply()
    {
        if (!_draftValid || DraftTarget() is not { } target)
        {
            foreach (var f in Enum.GetValues<DraftField>())
            {
                _touched.Add(f);
            }

            Revalidate();
            return;
        }

        OpenOverlay(ConfigurationOverlayKind.Change, target); // r5.4.4: the concise overlay, not the review dialog
    }

    private void RestorePrevious()
    {
        if (_s.Book.PreviousOf(AdapterId) is not { } previous || Ipv4Target.FromSnapshot(previous.Snapshot) is not { } target)
        {
            StatusText = "The saved previous configuration cannot be restored faithfully.";
            return;
        }

        OpenOverlay(ConfigurationOverlayKind.Restore, target);
    }

    /// <summary>Opens the review / editor on this instance's interface (fresh read; the target is fixed for the dialog).</summary>
    /// <param name="kind">Entry point.</param>
    /// <param name="initial">Target, or null.</param>
    /// <param name="startAtReview">Directly on the review.</param>
    public Ipv4EditViewModel? OpenEditor(Ipv4EditorKind kind, Ipv4Target? initial, bool startAtReview)
    {
        if (_adapter is not { } adapter || AdapterId is not { } adapterId || _s.Writer is null)
        {
            return null;
        }

        var current = _s.Reader?.Read(adapterId) ?? _snapshot;
        if (current is null)
        {
            StatusText = "The current configuration could not be read: nothing can be changed.";
            return null;
        }

        var checker = _s.Conflicts;
        var editor = new Ipv4EditViewModel(adapter, current, kind, initial, ApplyChangeAsync, _s.Arp, SaveProfileDraft,
            checker is null ? null : (address, ct) => checker.CheckAsync(address, current, adapterId, ct), startAtReview);
        EditorRequested?.Invoke(this, editor);
        return editor;
    }

    /// <summary>Sends one reviewed change. One write per interface at a time, whatever the number of windows.</summary>
    /// <param name="request">Reviewed and confirmed request.</param>
    public async Task<Ipv4ChangeResult> ApplyChangeAsync(Ipv4ChangeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_s.Writer is not { } writer)
        {
            return Ipv4ChangeResult.NotWritten(request.RequestId, Ipv4ChangeOutcome.Unavailable, "IPv4 changes are not available. Nothing was changed.");
        }

        if (!Same(request.AdapterId, AdapterId) || !_s.Gate.TryEnter(request.AdapterId))
        {
            return Ipv4ChangeResult.NotWritten(request.RequestId, Ipv4ChangeOutcome.Rejected,
                "Another operation is already running on this interface (or the instance shows another interface). Nothing was changed.");
        }

        IsBusy = true;
        _reconfiguring = true;
        _ping.Reset(); // intentional reconfiguration: not counted as loss
        StatusText = "Applying…";
        try
        {
            _s.Log(Severity.Information, EventCategory.Network, $"IPv4 change requested on {request.AdapterName}: {request.Target.Describe()}");
            var result = await _s.AroundReconfiguration(request.AdapterId, () => writer.ApplyAsync(request, CancellationToken.None)).ConfigureAwait(true);
            if (result.After is null && result.MayHaveChanged && _s.Reader is { } reader)
            {
                var id = request.AdapterId;
                result = result with { After = await Task.Run(() => reader.Read(id)).ConfigureAwait(true) };
            }

            if (result.Outcome == Ipv4ChangeOutcome.Applied && result.Before is { } before)
            {
                if (request.Operation == Ipv4Operation.Restore)
                {
                    _s.Book.ClearPrevious(request.AdapterId);
                }
                else
                {
                    _s.Book.SetPrevious(new IpPreviousConfiguration(request.AdapterId, _s.Time.GetUtcNow(), before));
                }

                _s.SaveBook();
                IsDirty = false;
                DraftNote = "Draft applied";
            }

            _s.Log(result.Outcome switch
            {
                Ipv4ChangeOutcome.Applied => Severity.Success,
                Ipv4ChangeOutcome.Cancelled or Ipv4ChangeOutcome.Rejected => Severity.Information,
                Ipv4ChangeOutcome.RollbackFailed or Ipv4ChangeOutcome.TimedOut => Severity.Error,
                _ => Severity.Warning,
            }, EventCategory.Network, $"IPv4 change on {request.AdapterName}: {result.Outcome} — {result.Message}");
            StatusText = $"{Format.LocalTime(_s.Time.GetUtcNow())} — {result.Outcome}: {result.Message}";
            return result;
        }
        finally
        {
            _s.Gate.Exit(request.AdapterId);
            _reconfiguring = false;
            IsBusy = false;
            _ping.Reset();
            NotifyChanged();
            OnPropertyChanged(nameof(PreviousText));
            RaiseCommands();
        }
    }

    private async Task RenewAsync(bool releaseFirst)
    {
        if (_s.Dhcp is not { } dhcp || _adapter is not { } adapter || AdapterId is not { } adapterId)
        {
            return;
        }

        if (releaseFirst && !_s.Confirm($"Release & Renew on {adapter.Name}: the interface loses its IPv4 address until the DHCP server answers. Connections through it will drop, and a new address is not guaranteed. Continue?"))
        {
            return;
        }

        if (!_s.Gate.TryEnter(adapterId))
        {
            StatusText = "Another operation is already running on this interface.";
            return;
        }

        var started = _s.Clock.Elapsed;
        IsBusy = true;
        _reconfiguring = releaseFirst;
        if (releaseFirst)
        {
            _ping.Reset();
        }

        StatusText = releaseFirst ? "Release & Renew requested…" : "Renew requested…";
        try
        {
            var result = await dhcp.RenewAsync(adapterId, adapter.Name, releaseFirst, CancellationToken.None).ConfigureAwait(true);
            var elapsed = _s.Clock.Elapsed - started;
            StatusText = $"{(releaseFirst ? "Release & Renew" : "Renew")}: {result.Message} Operation took {IpText.Seconds(elapsed)} (time until Windows answered, not the DHCP server's own response time).";
            _s.Log(result.Succeeded ? Severity.Information : Severity.Warning, EventCategory.Network, $"{adapter.Name}: DHCP {(releaseFirst ? "release & renew" : "renew")} — {result.Message}");
        }
        finally
        {
            _s.Gate.Exit(adapterId);
            _reconfiguring = false;
            IsBusy = false;
            _scheduler.KeepFast(_s.Clock.Elapsed);
            NotifyChanged();
        }
    }

    // ----- DNS cache (machine-wide) ------------------------------------------------------------------------------

    public AsyncRelayCommand FlushDnsCommand { get; }

    /// <summary>Result of the last flush (any instance): the cache is Windows-wide.</summary>
    public string? FlushText { get => _flushText; private set => SetProperty(ref _flushText, value); }

    private async Task FlushDnsAsync()
    {
        if (_s.DnsFlush is not { } flush
            || !_s.Confirm("Flush the Windows DNS cache? This affects every interface and application on this computer (not only this adapter)."))
        {
            return;
        }

        var report = await flush.FlushAsync().ConfigureAwait(true);
        _s.Log(report.Succeeded ? Severity.Information : Severity.Warning, EventCategory.Network, report.Text);
    }

    private void OnFlushCompleted(object? sender, DnsFlushReport report) => FlushText = report.Text;

    // ----- Profiles ----------------------------------------------------------------------------------------

    public RelayCommand SaveConfigCommand { get; }

    public RelayCommand LoadConfigCommand { get; }

    public RelayCommand ManageProfilesCommand { get; }

    /// <summary>The view shows the profiles window bound to this instance.</summary>
    public event EventHandler<IpProfilesViewModel>? ProfilesRequested;

    private void OpenProfiles()
    {
        var profiles = new IpProfilesViewModel(_s.Book, _s.SaveBook, () => (_adapter, _snapshot), _s.Confirm, _s.Time, DraftTarget);
        profiles.ApplyRequested += (_, profile) =>
        {
            if (_adapter is not null && !IpProfilesViewModel.CanApplyTo(profile, _adapter))
            {
                StatusText = $"Profile \"{profile.Name}\" is limited to {profile.AdapterName ?? profile.AdapterId}.";
                return;
            }

            LoadProfile(profile);
        };
        ProfilesRequested?.Invoke(this, profiles);
    }

    private string? SaveProfileDraft(string name, Ipv4Target target)
    {
        var now = _s.Time.GetUtcNow();
        var error = _s.Book.Add(new IpProfile { Id = Guid.NewGuid(), Name = name ?? string.Empty, Target = target, CreatedUtc = now, ModifiedUtc = now });
        return error ?? (_s.SaveBook() ? null : "Kept for this session only (the settings file could not be saved).");
    }

    // ----- Play / Stop ping ----------------------------------------------------------------------------------

    public RelayCommand PlayStopCommand { get; }

    public bool IsPinging => _ping.IsRunning;

    public PingDot Dot => _ping.Dot;

    private string? _pingFault;

    /// <summary>
    /// Phase 6.2.2-a5: state of this instance's own monitoring (Play / Stop), not the link and not the target's health:
    /// Stopped (Play not pressed), Waiting (started, no usable address / link yet, or no answer received yet), Running
    /// (requests are being sent), Error (cannot send: no ICMP service, invalid target, ICMP failure).
    /// </summary>
    public MonitoringRunState MonitorState =>
        !_ping.IsRunning ? MonitoringRunState.Stopped
        : _pingFault is not null ? MonitoringRunState.Error
        : _pulseWaiting || _link != LinkState.Up || _snapshot?.PrimaryAddress is null || _ping.Dot == PingDot.Collecting ? MonitoringRunState.Waiting
        : MonitoringRunState.Running;

    /// <summary>Short visible label of <see cref="MonitorState"/> ("Running", "Stopped", "Waiting", "Error").</summary>
    public string MonitorStateText => MonitorState switch
    {
        MonitoringRunState.Running => "Running",
        MonitoringRunState.Waiting => "Waiting",
        MonitoringRunState.Error => "Error",
        _ => "Stopped",
    };

    /// <summary>Tooltip / accessible description: the state in words, the scope limit, and the last result.</summary>
    public string MonitorStateToolTip => (MonitorState switch
    {
        MonitoringRunState.Running => "Monitoring running on this interface. ",
        MonitoringRunState.Waiting => _pulseWaiting
            ? "Monitoring started, but Pulse Core is paused (global pause or this measurement is suspended): nothing is sent, nothing is counted. "
            : _link != LinkState.Up || _snapshot?.PrimaryAddress is null
            ? "Monitoring started, waiting for a usable IPv4 address on this interface. "
            : "Monitoring started, waiting for the first answer. ",
        MonitoringRunState.Error => $"Monitoring cannot send: {_pingFault} ",
        _ => "Monitoring stopped (Play to start; it only concerns this interface). ",
    }) + MeasurementScope + " " + PingText;

    /// <summary>
    /// Phase 6.2.2-a5: true only when the measured path is known to be this interface — it carries the default route, so
    /// Windows sends from it. Otherwise the request is source-bound to this interface's address, but Windows (weak host
    /// model) may still send it through another interface: results are not presented as interface-specific.
    /// </summary>
    /// <remarks>
    /// Phase 6.4: when Pulse Core can check routes, the verdict decides — matched: interface-specific (route check); mismatch / no
    /// route: nothing is sent for this instance (Error). Without a route check (not available, or not sending yet) the
    /// a5 rule applies: specific only on the default-route interface.
    /// </remarks>
    public bool IsInterfaceSpecific => RouteVerdictNow switch
    {
        RouteVerdict.Matched => true,
        RouteVerdict.Mismatch or RouteVerdict.Unavailable => false,
        _ => _adapter?.IsDefaultRouteInterface == true,
    };

    private RouteVerdict RouteVerdictNow => _pingConsumer?.RouteVerdict ?? RouteVerdict.NotChecked;

    /// <summary>The measurement-scope sentence shown with the results.</summary>
    public string MeasurementScope => RouteVerdictNow switch
    {
        RouteVerdict.Matched => "Results are for this interface: route check matches it (Windows' route decision before each request; the source address is bound, egress is not capture-verified).",
        RouteVerdict.Mismatch => "Windows would route these requests through another interface: nothing is sent for this instance.",
        RouteVerdict.Unavailable => "No route from this interface's address to the target: nothing is sent.",
        _ => IsInterfaceSpecific
            ? "Results are for this interface (it carries the default route)."
            : "Source address of this interface; the route is not verified, so results may reflect another interface.",
    };

    /// <summary>Configurable ping target (IPv4; default 1.1.1.1).</summary>
    public string PingTarget
    {
        get => _pingTarget;
        set
        {
            if (SetProperty(ref _pingTarget, string.IsNullOrWhiteSpace(value) ? DefaultPingTarget : value.Trim()))
            {
                _ping.Reset();
                _pingFault = null;
                RaisePing();
            }
        }
    }

    /// <summary>"1.1.1.1 · 12 ms · 0 / 10 lost".</summary>
    public string PingText => !_ping.IsRunning ? $"Ping {_pingTarget}: stopped"
        : string.Create(CultureInfo.InvariantCulture,
            $"{_pingTarget} · {(_ping.LastRoundTrip is { } rtt ? IpText.Milliseconds(rtt) : "—")} · {_ping.Lost} / {_ping.Sent} lost");

    /// <summary>How the ping leaves the computer (binding), and its limits.</summary>
    public string PingNote => _snapshot?.PrimaryAddress is not { } source
        ? "No usable IPv4 on this interface: nothing is sent."
        : (RouteVerdictNow switch
            {
                RouteVerdict.Matched => $"Source {source.Address}; route check matches this interface (not a packet capture).",
                RouteVerdict.Mismatch => $"Source {source.Address}; Windows would route it through another interface: not sent.",
                RouteVerdict.Unavailable => $"Source {source.Address}; no route to the target from it: not sent.",
                _ => _adapter?.IsDefaultRouteInterface == true
                    ? $"Source {source.Address}; this interface carries the default route."
                    : $"Source {source.Address}; Windows may route it through another interface (binding not verified).",
            })
          + $" Reaching {_pingTarget} does not prove that every Internet service works.";

    private void TogglePing()
    {
        _pingFault = null;
        if (_ping.IsRunning)
        {
            _ping.Stop();
            ReleasePingLease(); // this instance only: other consumers of a shared stream continue
        }
        else
        {
            _ping.Start();
        }

        RaisePing();
    }

    /// <summary>
    /// Phase 6.4: Play / Stop as a Pulse Core lease. Each tick keeps the lease in step with the instance (interface,
    /// source address, target) and reads the new samples of its view — reading never sends anything. Hidden, minimised,
    /// docked or detached does not matter: only Play / Stop, the link and the address do. Timeouts and ICMP errors are
    /// loss; a request that could not be sent, a route mismatch or no route are monitoring errors, never loss.
    /// </summary>
    private void TickPing(TimeSpan now)
    {
        _ = now;
        if (!_ping.IsRunning)
        {
            ReleasePingLease();
            return;
        }

        if (_s.Icmp is not { } icmp || _s.Pulse is not { } pulse)
        {
            ReleasePingLease();
            SetPingFault("no ICMP service is available in this session.");
            return;
        }

        if (!Ipv4Math.TryParseAddress(_pingTarget, out var target))
        {
            ReleasePingLease();
            SetPingFault($"the ping target \"{_pingTarget}\" is not a valid IPv4 address.");
            return;
        }

        if (_reconfiguring || _link != LinkState.Up || _snapshot?.PrimaryAddress is not { } source || AdapterId is not { } adapterId)
        {
            // Link down, no usable address, or an intentional change in progress: nothing is sent, nothing is counted
            // (no fabricated loss). The state shows "Waiting".
            if (ReleasePingLease() || _pingFault is not null)
            {
                _pingFault = null;
                RaisePing();
            }

            return;
        }

        var subscription = new PulseSubscription
        {
            ConsumerId = "ip:" + InstanceId.ToString("N"),
            ConsumerName = "IP — " + (_adapter?.Name ?? adapterId),
            Purpose = "IP Configuration instance: Play / Stop ping",
            Probe = new PulseProbeDefinition
            {
                Protocol = ProbeProtocol.IcmpEcho,
                ContextKind = ProbeKind.Internet,
                AdapterId = adapterId,
                AdapterName = _adapter?.Name ?? adapterId,
                SourceAddress = source.Address,
                Target = target.ToString(),
                Timeout = PingTimeout,
                InterfaceBindingGuaranteed = false, // Phase 6.4 review: never claimed; the route check is reported instead
                Transport = icmp,
            },
            Interval = PingInterval,
            StatisticsWindow = TimeSpan.FromSeconds(60),
            Route = PulseRouteRequirement.InterfaceConstrained, // results are for this interface or not at all
        };

        _pingConsumer ??= new PulseProbeConsumer(pulse);
        if (_pingConsumer.Sync(subscription) is { } refused)
        {
            SetPingFault("the monitoring engine refused this request (" + refused + ").");
            return;
        }

        ReadPingSamples(_pingConsumer);
    }

    private void ReadPingSamples(PulseProbeConsumer consumer)
    {
        var read = consumer.Read();
        var changed = false;
        if (read.NewMeasurement || read.NewContext)
        {
            // A new measurement (target, source or interface changed), or a new context (resume from sleep):
            // earlier figures are history.
            _ping.Reset();
            changed = true;
        }

        foreach (var sample in read.Samples)
        {
            switch (sample.Outcome)
            {
                case ProbeOutcome.Success:
                    _ping.Add(sample.RoundTripTime);
                    _pingFault = null;
                    break;
                case ProbeOutcome.Timeout:
                case ProbeOutcome.IcmpUnreachable:
                    _ping.Add(null); // no echo reply: loss
                    _pingFault = null;
                    break;
                default:
                    _pingFault = "ICMP error (the request could not be sent from this interface)."; // ours, not loss
                    break;
            }

            changed = true;
        }

        var state = consumer.State;
        var waiting = PulseProbeConsumer.IsWaiting(state);
        if (waiting != _pulseWaiting)
        {
            _pulseWaiting = waiting;
            changed = true;
        }

        var routeFault = PulseProbeConsumer.RouteRefusal(state);
        if (routeFault is not null && _pingFault != routeFault)
        {
            _pingFault = routeFault;
            changed = true;
        }
        else if (routeFault is null && _pingFault is { } fault
                 && (fault.StartsWith("route mismatch", StringComparison.Ordinal) || fault.StartsWith("no route", StringComparison.Ordinal)))
        {
            _pingFault = null;
            changed = true;
        }

        if (changed || _shownMonitor != (MonitorState, IsInterfaceSpecific))
        {
            RaisePing();
        }
    }

    /// <summary>Releases the ping lease (fire and forget: the core drains in the background). True when one was held.</summary>
    private bool ReleasePingLease()
    {
        if (_pingConsumer?.Release() != true)
        {
            return false;
        }

        _pulseWaiting = false;
        return true;
    }

    private void SetPingFault(string fault)
    {
        if (_pingFault != fault)
        {
            _pingFault = fault;
            RaisePing();
        }
    }

    private void RaisePing()
    {
        _shownMonitor = (MonitorState, IsInterfaceSpecific);
        OnPropertyChanged(nameof(MonitorState));
        OnPropertyChanged(nameof(MonitorStateText));
        OnPropertyChanged(nameof(MonitorStateToolTip));
        OnPropertyChanged(nameof(IsInterfaceSpecific));
        OnPropertyChanged(nameof(MeasurementScope));
        OnPropertyChanged(nameof(IsPinging));
        OnPropertyChanged(nameof(Dot));
        OnPropertyChanged(nameof(PingText));
        OnPropertyChanged(nameof(PingNote));
        OnPropertyChanged(nameof(SimpleMonitoring));
    }

    // ----- Helpers -------------------------------------------------------------------------------------------

    private void RaiseCommands()
    {
        RaiseRestore();
        OnPropertyChanged(nameof(CanWrite));
        OnPropertyChanged(nameof(CanRenew));
        ApplyCommand.RaiseCanExecuteChanged();
        LoadDhcpCommand.RaiseCanExecuteChanged();
        RenewCommand.RaiseCanExecuteChanged();
        ReleaseRenewCommand.RaiseCanExecuteChanged();
        ReturnToDhcpCommand.RaiseCanExecuteChanged();
        ToggleDhcpCommand.RaiseCanExecuteChanged();
        RestorePreviousCommand.RaiseCanExecuteChanged();
        FlushDnsCommand.RaiseCanExecuteChanged();
        PlayStopCommand.RaiseCanExecuteChanged();
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Phase 6.2.2: released (Close, configuration restore, Quit). A closed instance is never reused.</summary>
    public bool IsDisposed => _disposed;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _ping.Stop();
        ReleasePingLease();
        _interfaces.Dispose();
        if (_s.Notifier is not null)
        {
            _s.Notifier.Changed -= OnWindowsChanged;
        }

        if (_s.DnsFlush is not null)
        {
            _s.DnsFlush.Completed -= OnFlushCompleted;
        }
    }
}

/// <summary>r5.4.4: asks a visible view of the instance to show the overlay anchored to itself.</summary>
public sealed class OverlayRequestEventArgs(ConfigurationOverlayViewModel overlay) : EventArgs
{
    public ConfigurationOverlayViewModel Overlay { get; } = overlay;

    public bool Handled { get; set; }
}
