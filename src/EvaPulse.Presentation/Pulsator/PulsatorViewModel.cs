using System.Collections.ObjectModel;
using System.Net;
using System.Text.Json.Nodes;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;
using EvaPulse.Core.Pulse;
using EvaPulse.Core.Recording;
using EvaPulse.Presentation.Chart;
using EvaPulse.Presentation.Interfaces;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Pulsator;

/// <summary>Services of the Pulsator instances (application-scoped, shared).</summary>
public sealed class PulsatorServices
{
    public required PulseCore Pulse { get; init; }

    /// <summary>Interfaces offered (Ethernet / Wi-Fi / others with IPv4).</summary>
    public required Func<IReadOnlyList<NetworkAdapterInfo>> Adapters { get; init; }

    /// <summary>
    /// 6.5-r2: shared passive interface context (one list read for every module instance). Null: each Pulsator reads
    /// through its own context built from <see cref="Adapters"/> (same behaviour, tests).
    /// </summary>
    public InterfaceContext? Interfaces { get; init; }

    /// <summary>IPv4 state of an interface (address, gateway, DNS); read in the background.</summary>
    public IIpv4ConfigurationReader? Reader { get; init; }

    /// <summary>ICMP transport (shared with Classic and IP instances so equivalent requests share one stream).</summary>
    public IProbe? Icmp { get; init; }

    /// <summary>DNS transport (genuine DNS queries).</summary>
    public IProbe? Dns { get; init; }

    public Func<string, bool> Confirm { get; init; } = _ => false;

    /// <summary>How often the interface's IPv4 state is re-read while the Pulsator is open.</summary>
    public TimeSpan ReadInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>6.5-m2: read-only route checks (Windows' gateway choice, discovery constraint). Null: not available.</summary>
    public IRouteVerifier? Routes { get; init; }

    /// <summary>6.5-m2: TTL-limited ICMP echo for upstream discovery. Null: discovery unavailable (manual target).</summary>
    public IHopProbe? Hops { get; init; }

    /// <summary>6.5-m2: host-name resolution through the interface's own DNS server. Null: host names unavailable.</summary>
    public IHostResolver? Resolver { get; init; }

    /// <summary>6.5-m2: bounds of one upstream discovery run.</summary>
    public UpstreamDiscoveryOptions Discovery { get; init; } = new();

    /// <summary>6.5-m3.1: passive WLAN connection attributes (Wi-Fi adapters only), read with the interface read. Null: none.</summary>
    public IWirelessInformationService? Wireless { get; init; }

    /// <summary>
    /// 6.5-m4: the application's shared recording store (one writer, one local database created by the first Record).
    /// Null: recording unavailable (the Record control says so).
    /// </summary>
    public IRecordingStore? Recording { get; init; }

    /// <summary>6.5-m5: opens the Session Manager. Null: unavailable.</summary>
    public Action? OpenSessions { get; init; }
}

/// <summary>Monitoring state of a Pulsator instance (explicit: nothing runs before Play).</summary>
public enum PulsatorRunState
{
    Stopped,
    Running,
    Paused,
}

/// <summary>
/// Phase 6.5 — Pulsator: a heartbeat instrument for one interface (several instances: Ethernet, Wi-Fi, VPN…). Three
/// editable probes (Gateway, Upstream, Internet), each a Pulse Core lease constrained to the selected interface while
/// monitoring runs. Play / Pause / Stop are explicit and per instance; opening, hiding or moving the widget never sends
/// anything. 6.5-r3: docked in a Workspace zone or in its own window, through the common hosting path.
/// </summary>
public sealed class PulsatorViewModel : HostedModule, IDisposable
{
    private readonly IMonotonicClock _clock;
    private readonly InterfaceSelection _interfaces; // r2: this Pulsator's own adapter selection
    private DockZone _zone = DockZone.Right;
    private string? _adapterId;
    private NetworkAdapterInfo? _adapter;
    private Ipv4Snapshot? _snapshot;
    private Task<(Ipv4Snapshot?, WifiInfo?)>? _reading;
    private TimeSpan? _lastRead;
    private PulsatorRunState _run = PulsatorRunState.Stopped;
    private bool _disposed;
    private readonly PulsatorTargets _targets; // m2: gateway route, host names, upstream discovery

    public PulsatorViewModel(Guid instanceId, string? adapterId, PulsatorServices services, IEnumerable<PulsatorSlotConfig>? slots = null)
    {
        InstanceId = instanceId;
        Services = services ?? throw new ArgumentNullException(nameof(services));
        _clock = services.Pulse.Clock;
        _adapterId = adapterId;
        _interfaces = (services.Interfaces ?? new InterfaceContext(services.Adapters, null, _clock)).CreateSelection(adapterId);
        _targets = new PulsatorTargets(services);
        services.Pulse.SystemPowerChanged += OnPowerChanged; // m3: real sleep / resume markers (no polling)
        PropertyChanged += OnOwnPropertyChanged;
        var saved = (slots ?? []).ToDictionary(s => s.Kind);
        foreach (var kind in new[] { PulsatorSlotKind.Gateway, PulsatorSlotKind.Upstream, PulsatorSlotKind.Internet })
        {
            Slots.Add(new PulsatorSlotViewModel(this, saved.TryGetValue(kind, out var config) ? config : PulsatorSlotConfig.Default(kind)));
        }

        RefreshAdaptersCommand = new RelayCommand(() => ApplyAdapters(_interfaces.Refresh())); // r5.1 UX-01
        PlayCommand = new RelayCommand(Play, () => _run != PulsatorRunState.Running && _adapterId is not null);
        PauseCommand = new RelayCommand(Pause, () => _run == PulsatorRunState.Running);
        StopCommand = new RelayCommand(Stop, () => _run != PulsatorRunState.Stopped);
        RediscoverCommand = new RelayCommand(Rediscover, () => _run == PulsatorRunState.Running);
        TogglePlayCommand = new RelayCommand(() => { if (_run == PulsatorRunState.Running) { Pause(); } else { Play(); } }, () => _adapterId is not null);
        SelectAdapterCommand = new RelayCommand<NetworkAdapterInfo>(a => { if (a is not null) { SelectedAdapterChoice = a; } });
        Recorder = new PulsatorRecorder(this);
        RecordCommand = new RelayCommand(() => { if (Recorder.IsRecording) { StopRecording(); } else { StartRecording(DefaultRecordingName(), preRoll: false); } },
            () => Services.Recording is not null);
        ToggleRecordPanelCommand = new RelayCommand(() => { if (Recorder.IsRecording) { StopRecording(); } else { OpenRecordPanel(!IsRecordPanelOpen); } });
        StartRecordingCommand = new RelayCommand(() => StartRecording(RecordingName, RecordPreRoll), () => !Recorder.IsRecording && Services.Recording is not null);
        StopRecordingCommand = new RelayCommand(StopRecording, () => Recorder.IsRecording);
        CancelRecordPanelCommand = new RelayCommand(() => OpenRecordPanel(false));
        OpenSessionsCommand = new RelayCommand(() => Services.OpenSessions?.Invoke(), () => Services.OpenSessions is not null);
        RefreshAdapters();
        LoadPresentation(floating: true, recalled: false, hidden: false, minimized: false); // default: its own window (dockable since r3)
    }

    public Guid InstanceId { get; }

    internal PulsatorServices Services { get; }

    public override string Id => "pulsator:" + InstanceId.ToString("N");

    public override string TypeId => "pulsator";

    public override string Title => _adapter is { } a ? $"Pulsator — {a.Name}" : "Pulsator";

    public override DockZone Zone
    {
        get => _zone;
        set => _zone = value;
    }

    /// <summary>6.5-m3: Simple is a small instrument (≈ 240 × 150); Advanced a diagnostic one (rows + full chart).</summary>
    // m3.2 (Kura reversed the ultra-mini constraint): Simple ≈ 320 × 210 content-fit; Advanced ≈ 660 × 460, chart-first.
    protected override WidgetMetrics DeclaredMetrics => IsAdvanced ? new(420, 360, 660, 460) : new(290, 190, 320, 210);

    /// <summary>
    /// 6.5-m3: Simple (three lights, the Internet latency, a 60 s lifeline) / Advanced (lights, three compact rows, the
    /// full timeline). Same live instance: switching changes only the presentation.
    /// </summary>
    public override bool SupportsPresentationModes => true;

    /// <summary>6.5-m3: Advanced stretches on both axes (the chart takes the room); Simple fits its content, compact width.</summary>
    public override ModuleSizing Sizing => IsAdvanced ? AdvancedSizing : SimpleSizing;

    private static readonly ModuleSizing AdvancedSizing = new(StretchHeight: true, MinWindowWidth: 420, OpenAtPreferredSize: true);
    private static readonly ModuleSizing SimpleSizing = new(StretchHeight: false, MaxContentWidth: 360, MinWindowWidth: 290);

    // ----- 6.5-m3 timeline ------------------------------------------------------------------------------------------

    private readonly ChartViewport _viewport = new();
    private ChartMetric _metric = ChartMetric.Latency;
    private readonly ChartEventLog _events = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<ChartEvent> _pendingEvents = new();
    private InterfaceObservation? _lastObservation;

    /// <summary>A failed WLAN read yields no Wi-Fi observation (never a fake disconnection).</summary>
    private static WifiInfo? ReadWifi(IWirelessInformationService? wireless, string adapterId)
    {
        try
        {
            return wireless?.GetWifiInfo(adapterId);
        }
        catch (Exception)
        {
            return null;
        }
    }
    private bool _listed = true;

    /// <summary>
    /// m3.1: passive interface observations (reads already made: IPv4 state every read interval, WLAN attributes for a
    /// Wi-Fi adapter, Windows' adapter list) → evidence-labelled events while monitoring (running or paused). Stopped:
    /// nothing is recorded and the next Play starts from a new baseline.
    /// </summary>
    private void Observe(Ipv4Snapshot? snapshot, WifiInfo? wifi, TimeSpan now)
    {
        if (_run == PulsatorRunState.Stopped || _adapterId is null)
        {
            _lastObservation = null;
            return;
        }

        var observation = new InterfaceObservation(_listed, _adapter?.Kind ?? _lastObservation?.Kind ?? AdapterKind.Other,
            _adapter?.Name ?? _lastObservation?.Name ?? _adapterId, snapshot, wifi);
        foreach (var item in InterfaceObserver.Diff(_lastObservation, observation, now, Services.ReadInterval))
        {
            _pendingEvents.Enqueue(item);
        }

        _lastObservation = observation;
        ObserveOutage(observation, now);
    }

    // ----- m3.2 observed outages (spans; never samples, failures or loss) --------------------------------------------

    private readonly OutageLog _outages = new();
    private bool _outageBaseline;      // a read was classified during the current observation (Play … Pause / Stop / sleep)
    private bool _lastWasDown;
    private bool _listedDuringObservation;

    /// <summary>Observed outages of the selected interface while monitoring (chart rail / band, lights, status text).</summary>
    public OutageLog Outages => _outages;

    /// <summary>The outage open now, if any.</summary>
    public OutageSpan? CurrentOutage => _outages.Current;

    public bool HasOutage => _outages.Current is not null;

    /// <summary>Concise current state ("LINK DOWN · 20 s"), empty without an open outage.</summary>
    public string OutageText => _outages.Current is { } o ? $"{o.Title.ToUpperInvariant()} · {OutageSpan.DurationText(o.Duration(_clock.Elapsed))}" : string.Empty;

    public string OutageToolTip => _outages.Current is { } o ? o.Describe(LocalTime, _clock.Elapsed) : string.Empty;

    private void ObserveOutage(InterfaceObservation observation, TimeSpan now)
    {
        if (_run != PulsatorRunState.Running || _suspended)
        {
            return; // paused / asleep: nothing observed as an outage (the pause or sleep already ended any open span)
        }

        if (observation.Listed)
        {
            _listedDuringObservation = true;
        }

        var (known, down) = OutageLog.Classify(observation, _listedDuringObservation);
        if (!known)
        {
            return;
        }

        var before = _outages.Version;
        var evidence = InterfaceObserver.Evidence(Services.ReadInterval)
            + (down == OutageKind.AdapterUnavailable ? "; adapter absent from Windows' adapter list" : down is null ? string.Empty : "; interface state read");
        _outages.Observe(down, now, observation.Name, _outageBaseline && !_lastWasDown, evidence);
        _outageBaseline = true;
        _lastWasDown = down is not null;
        if (_outages.Version != before)
        {
            RaiseOutage();
        }
    }

    /// <summary>Monitoring stops observing (pause, stop, sleep, interface switch): an open span ends as "not observed".</summary>
    private void EndOutageObservation(TimeSpan at, string reason)
    {
        var before = _outages.Version;
        _outages.EndObservation(at, reason);
        _outageBaseline = false;
        _lastWasDown = false;
        _listedDuringObservation = false;
        if (_outages.Version != before)
        {
            RaiseOutage();
        }
    }

    private void RaiseOutage()
    {
        OnPropertyChanged(nameof(Outages));
        OnPropertyChanged(nameof(CurrentOutage));
        OnPropertyChanged(nameof(HasOutage));
        OnPropertyChanged(nameof(OutageText));
        OnPropertyChanged(nameof(OutageToolTip));
        OnPropertyChanged(nameof(LatencyCaption));
        foreach (var slot in Slots)
        {
            slot.RaiseLight();
        }
    }

    /// <summary>Incidents of the event log (recomputed when it changes), newest first.</summary>
    public IReadOnlyList<NetworkIncident> Incidents
    {
        get
        {
            if (_incidentsVersion != _events.Version)
            {
                _incidentsVersion = _events.Version;
                _incidents = IncidentBuilder.Build(_events.All(), Slots.Select(s => s.Label).ToArray()).Reverse().ToArray();
            }

            return _incidents;
        }
    }

    private TimeSpan? _firstSample;
    private long _incidentsVersion = -1;
    private IReadOnlyList<NetworkIncident> _incidents = [];

    /// <summary>One line per incident, for the keyboard-accessible list (local time, duration, facts, possibility).</summary>
    public IReadOnlyList<string> IncidentLines => Incidents.Select(i =>
        $"{LocalTime(i.Start)}{(i.End is { } end ? $" – {LocalTime(end)} ({ChartViewport.ViewLabel(end - i.Start)})" : " · ongoing / end not observed")}"
        + $"{(i.Affected.Count > 0 ? " · " + string.Join(", ", i.Affected) : string.Empty)}\nObserved: {i.Observed}\nPossibly: {i.Interpretation}").ToArray();

    public bool HasIncidents => Incidents.Count > 0;

    public string IncidentsHeader => Incidents.Count == 0 ? "Incidents" : $"Incidents ({Incidents.Count})";

    private bool _showIncidents;
    private bool _fullScale;

    /// <summary>m3.1: Full range (the scale holds the highest value) instead of the robust Auto scale. Kept across Freeze / Live, period and mode.</summary>
    public bool FullScale { get => _fullScale; set => SetProperty(ref _fullScale, value); }

    public bool ShowIncidents { get => _showIncidents; set => SetProperty(ref _showIncidents, value); }

    /// <summary>Formats a monotonic time as local wall-clock time (chart tooltips).</summary>
    public Func<TimeSpan, string> TimeFormatter => LocalTime;

    /// <summary>m3.1: short available-range text (or null); the full explanation is <see cref="RetentionNote"/>.</summary>
    public string? AvailableRangeText
    {
        get
        {
            // the first sample ever kept (not the oldest still kept): older than the retention → eviction, not a late start
            var first = Slots.Select(s => s.Series.FirstTime).Where(t => t is not null).Min();
            if (first is null)
            {
                _firstSample = null;
            }
            else if (_firstSample is null || first < _firstSample)
            {
                _firstSample = first;
            }

            return _viewport.AvailableRange(_clock.Elapsed, _firstSample);
        }
    }

    // ----- m3.1 plotted-series filter (Advanced chart only; never the probes themselves) -------------------------------

    public bool PlotGateway { get => Gateway.IsPlotted; set { Gateway.IsPlotted = value; RaisePlotted(); } }

    public bool PlotUpstream { get => Upstream.IsPlotted; set { Upstream.IsPlotted = value; RaisePlotted(); } }

    public bool PlotInternet { get => Internet.IsPlotted; set { Internet.IsPlotted = value; RaisePlotted(); } }

    public bool NothingPlotted => !Gateway.IsPlotted && !Upstream.IsPlotted && !Internet.IsPlotted;

    internal void RaisePlotted()
    {
        OnPropertyChanged(nameof(PlotGateway));
        OnPropertyChanged(nameof(PlotUpstream));
        OnPropertyChanged(nameof(PlotInternet));
        OnPropertyChanged(nameof(NothingPlotted));
        OnPropertyChanged(PresentationProperty); // saved with the window state
        ConfigChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The chart's metric (Latency / Jitter / Loss).</summary>
    public ChartMetric Metric
    {
        get => _metric;
        set
        {
            if (SetProperty(ref _metric, value))
            {
                OnPropertyChanged(nameof(MetricDefinition));
                OnPropertyChanged(nameof(MetricUnit));
            }
        }
    }

    public IReadOnlyList<ChartMetric> MetricChoices { get; } = [ChartMetric.Latency, ChartMetric.Jitter, ChartMetric.Loss];

    public string MetricDefinition => ChartMetrics.Definition(_metric);

    public string MetricUnit => ChartMetrics.Unit(_metric);

    /// <summary>Displayed range (Live / frozen, presets, previous / next). Never changes monitoring.</summary>
    public ChartViewport Viewport => _viewport;

    public IReadOnlyList<string> PeriodChoices { get; } = ["1m", "5m", "10m", "1h"];

    public string PeriodChoice
    {
        get => _viewport.Period.TotalMinutes switch { >= 60 => "1h", >= 10 => "10m", >= 5 => "5m", _ => "1m" };
        set
        {
            var period = value switch { "5m" => TimeSpan.FromMinutes(5), "10m" => TimeSpan.FromMinutes(10), "1h" => TimeSpan.FromHours(1), _ => TimeSpan.FromMinutes(1) };
            _viewport.SetPeriod(period);
            RaiseTimeline();
        }
    }

    public bool IsLive => _viewport.IsLive;

    public bool IsFrozen => !_viewport.IsLive;

    public TimeSpan RangeStart => _viewport.Range(_clock.Elapsed).Start;

    public TimeSpan RangeEnd => _viewport.Range(_clock.Elapsed).End;

    public TimeSpan Period => _viewport.Period;

    /// <summary>"Live · last 5 min" / "Frozen · 14:02:10 – 14:07:10" (local time of the computer).</summary>
    public string RangeText
    {
        get
        {
            var (start, end) = _viewport.Range(_clock.Elapsed);
            return _viewport.IsLive
                ? $"Live · last {ChartViewport.ViewLabel(_viewport.Period)}"
                : $"Frozen · {LocalTime(start)} – {LocalTime(end)}";
        }
    }

    /// <summary>Honest note when the range reaches before the 15 min kept in memory (e.g. 1 h view).</summary>
    public string? RetentionNote => _viewport.RetentionNote(_clock.Elapsed);

    /// <summary>The bounded event log (context changes, user actions, sleep, measured failure / recovery).</summary>
    public ChartEventLog Events => _events;

    public RelayCommand FreezeCommand => _freeze ??= new RelayCommand(() => { _viewport.Freeze(_clock.Elapsed); RaiseTimeline(); }, () => _viewport.IsLive);

    public RelayCommand LiveCommand => _live ??= new RelayCommand(() => { _viewport.Live(); RaiseTimeline(); }, () => !_viewport.IsLive);

    public RelayCommand PreviousCommand => _previous ??= new RelayCommand(() => { _viewport.Previous(_clock.Elapsed); RaiseTimeline(); });

    public RelayCommand NextCommand => _next ??= new RelayCommand(() => { _viewport.Next(_clock.Elapsed); RaiseTimeline(); }, () => !_viewport.IsLive);

    public RelayCommand ZoomInCommand => _zoomIn ??= new RelayCommand(() => { _viewport.ZoomIn(); RaiseTimeline(); });

    public RelayCommand ZoomOutCommand => _zoomOut ??= new RelayCommand(() => { _viewport.ZoomOut(); RaiseTimeline(); });

    private RelayCommand? _freeze, _live, _previous, _next, _zoomIn, _zoomOut;

    /// <summary>Local wall-clock time of a monotonic instant (display only; series stay monotonic, see ARCHITECTURE).</summary>
    public string LocalTime(TimeSpan monotonic)
    {
        var utc = Services.Pulse.Time.GetUtcNow() - (_clock.Elapsed - monotonic);
        return utc.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Adds an event observed by this Pulsator (any thread: applied on the next tick).</summary>
    internal void RecordEvent(ChartEventKind kind, string text, TimeSpan? at = null) =>
        _pendingEvents.Enqueue(new ChartEvent(at ?? _clock.Elapsed, kind, text));

    internal void RecordEvent(ChartEvent item) => _pendingEvents.Enqueue(item);

    /// <summary>Name of the selected interface (events).</summary>
    public string AdapterName => _adapter?.Name ?? _adapterId ?? string.Empty;

    private void FlushEvents()
    {
        var added = false;
        while (_pendingEvents.TryDequeue(out var item))
        {
            _events.Add(item);
            Recorder.Event(item); // m4: written only while a recording session is open
            added = true;
            if (item.Kind == ChartEventKind.Sleep && item.Text.StartsWith("Computer going", StringComparison.Ordinal))
            {
                EndOutageObservation(item.Time, "computer went to sleep"); // m3.2: sleep is neutral, never an outage
            }
        }

        if (added)
        {
            OnPropertyChanged(nameof(Incidents));
            OnPropertyChanged(nameof(IncidentLines));
            OnPropertyChanged(nameof(IncidentsHeader));
            OnPropertyChanged(nameof(HasIncidents));
        }
    }

    private void RaiseTimeline()
    {
        OnPropertyChanged(nameof(PeriodChoice));
        OnPropertyChanged(nameof(Period));
        OnPropertyChanged(nameof(IsLive));
        OnPropertyChanged(nameof(IsFrozen));
        OnPropertyChanged(nameof(RangeStart));
        OnPropertyChanged(nameof(RangeEnd));
        OnPropertyChanged(nameof(RangeText));
        OnPropertyChanged(nameof(RetentionNote));
        OnPropertyChanged(nameof(AvailableRangeText));
        _freeze?.RaiseCanExecuteChanged();
        _live?.RaiseCanExecuteChanged();
        _next?.RaiseCanExecuteChanged();
    }

    private void OnPowerChanged(object? sender, bool suspended)
    {
        _suspended = suspended; // m3.2: no outage is observed while the computer sleeps
        RecordEvent(ChartEventKind.Sleep, suspended ? "Computer going to sleep" : "Computer resumed");
    }

    private volatile bool _suspended;

    private void OnOwnPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PresentationMode))
        {
            ResetMetrics(); // Simple / Advanced declare other sizes; nothing else changes (same leases, histories, alerts)
            OnPropertyChanged(nameof(Sizing));
        }
    }

    public ObservableCollection<PulsatorSlotViewModel> Slots { get; } = [];

    public ObservableCollection<NetworkAdapterInfo> AdapterChoices { get; } = [];

    public string? AdapterId
    {
        get => _adapterId;
        set
        {
            if (value == _adapterId || value is null)
            {
                return;
            }

            if (_run != PulsatorRunState.Stopped)
            {
                RecordEvent(new ChartEvent(_clock.Elapsed, ChartEventKind.ContextChange, "Interface switched by the user", null, $"{_adapter?.Name ?? _adapterId} → {value}", "user action"));
            }

            _lastObservation = null; // another interface: a new observation baseline
            EndOutageObservation(_clock.Elapsed, "interface switched");
            _adapterId = value;
            _interfaces.Select(value); // this Pulsator only
            _snapshot = null;
            _lastRead = null;
            RefreshAdapters();
            OnPropertyChanged();
            OnPropertyChanged(nameof(Title));
            ConfigChanged?.Invoke(this, EventArgs.Empty);
            TogglePlayCommand?.RaiseCanExecuteChanged();
            SyncSlots(); // a different interface: every lease moves (new series), or waits for its address
        }
    }

    /// <summary>
    /// r5.4.2 (blank selector): the selector's item, by identity — the element of <see cref="AdapterChoices"/> whose id is
    /// the selected one (null only when that adapter is not listed at all). The selector no longer matches by value, so a
    /// list rebuild, a respelled id or a pending value can no longer leave the box empty while the status names the
    /// interface. Choosing an item selects its adapter (same path as before). Null from the control (list being rebuilt)
    /// is ignored: it never clears the selection.
    /// </summary>
    public NetworkAdapterInfo? SelectedAdapterChoice
    {
        get => AdapterChoices.FirstOrDefault(a => string.Equals(a.Id, _adapterId, StringComparison.OrdinalIgnoreCase));
        set
        {
            if (value is not null)
            {
                AdapterId = value.Id;
            }

            OnPropertyChanged(); // a refused null re-selects the current item
        }
    }

    public string AdapterText => _adapter is { } a ? $"{a.Name} · {_snapshot?.PrimaryAddress?.Address.ToString() ?? "no IPv4 address"}" : "Choose an interface";

    public PulsatorRunState RunState => _run;

    // ----- 6.5-m4 explicit recording (Black Box) --------------------------------------------------------------------

    /// <summary>This instance's recorder (shared by Simple / Advanced and docked / detached views).</summary>
    public PulsatorRecorder Recorder { get; }

    /// <summary>m4.1: Rec — starts recording at once (automatic name, no pre-roll); while recording, stops and finalizes.</summary>
    public RelayCommand RecordCommand { get; }

    /// <summary>m4.1: "Record options…" — the small anchored overlay (custom name, pre-roll) before starting.</summary>
    public RelayCommand ToggleRecordPanelCommand { get; }

    public RelayCommand StartRecordingCommand { get; }

    public RelayCommand StopRecordingCommand { get; }

    public RelayCommand CancelRecordPanelCommand { get; }

    /// <summary>m5: "Recorded sessions…" — the Session Manager (offline review).</summary>
    public RelayCommand OpenSessionsCommand { get; }

    private bool _isRecordPanelOpen;
    private string _recordingName = string.Empty;
    private bool _recordPreRoll;

    /// <summary>The small "Record options" overlay (name, pre-roll, Start) is open (closes on Escape or a click outside).</summary>
    public bool IsRecordPanelOpen { get => _isRecordPanelOpen; set => SetProperty(ref _isRecordPanelOpen, value); }

    /// <summary>Editable name of the next recording (prefilled when the panel opens).</summary>
    public string RecordingName { get => _recordingName; set => SetProperty(ref _recordingName, value ?? string.Empty); }

    /// <summary>Explicit pre-roll (default off): copy up to 60 s still held in memory. Never synthesized.</summary>
    public bool RecordPreRoll { get => _recordPreRoll; set => SetProperty(ref _recordPreRoll, value); }

    public bool IsRecording => Recorder.IsRecording;

    public bool CanRecord => Services.Recording is not null;

    public string RecordingText => Recorder.StateText;

    public string? RecordingError => Recorder.Error;

    /// <summary>m4.1: compact one-line state beside the control (empty when idle without error).</summary>
    public string RecordingStatus => Recorder.IsRecording ? Recorder.StateText : Recorder.Error is { } error ? $"Not recording — {error}" : string.Empty;

    /// <summary>Tooltip of the Record control (what it does and does not do).</summary>
    public string RecordToolTip => !CanRecord
        ? "Recording is not available in this build"
        : Recorder.IsRecording
            ? $"{Recorder.StateText} — “{Recorder.Name}”. Click to stop and finalize the recording."
            : "Record now: this Pulsator's measurements, events and outages go to the local recording database until you stop (never starts monitoring). Name and pre-roll: Record options… in the menu.";

    public string RecordGlyph => Recorder.IsRecording ? "■" : "●";

    /// <summary>Practical default name: interface and local start time.</summary>
    internal string DefaultRecordingName() =>
        $"Pulsator {(_adapter?.Name ?? "no interface")} — {LocalDateTime(_clock.Elapsed)}";

    private string LocalDateTime(TimeSpan at) =>
        (Services.Pulse.Time.GetLocalNow() - (_clock.Elapsed - at)).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The monitoring context at Record (probes, targets, protocols, intervals) — written once with the session.</summary>
    internal string RecordingContext() => string.Join("; ", Slots.Select(s =>
        $"{s.Label} {s.ProtocolName} {s.RecordedTarget} every {s.Config.Interval.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} s"));

    private void OpenRecordPanel(bool open)
    {
        if (open)
        {
            RecordingName = DefaultRecordingName();
            RecordPreRoll = false; // default off, chosen each time
        }

        IsRecordPanelOpen = open;
    }

    private void StartRecording(string name, bool preRoll)
    {
        if (Recorder.Start(name, preRoll))
        {
            IsRecordPanelOpen = false;
        }

        RaiseRecording();
    }

    private void StopRecording()
    {
        Recorder.Stop();
        RaiseRecording();
    }

    private void RaiseRecording()
    {
        OnPropertyChanged(nameof(IsRecording));
        OnPropertyChanged(nameof(RecordingText));
        OnPropertyChanged(nameof(RecordingError));
        OnPropertyChanged(nameof(RecordingStatus));
        OnPropertyChanged(nameof(RecordToolTip));
        OnPropertyChanged(nameof(RecordGlyph));
        StartRecordingCommand.RaiseCanExecuteChanged();
        StopRecordingCommand.RaiseCanExecuteChanged();
    }

    public string RunText => _run switch
    {
        PulsatorRunState.Running => "Monitoring",
        PulsatorRunState.Paused => "Paused (this Pulsator only)",
        _ => "Stopped — press Play to start",
    };

    /// <summary>r5.1 (UX-01): re-reads the interface list now (bounded, passive; never changes the selection or sends).</summary>
    public RelayCommand RefreshAdaptersCommand { get; }

    public RelayCommand PlayCommand { get; }

    public RelayCommand PauseCommand { get; }

    public RelayCommand StopCommand { get; }

    /// <summary>6.5-m2: runs a new bounded upstream discovery now (while monitoring runs).</summary>
    public RelayCommand RediscoverCommand { get; }

    /// <summary>6.5-m3 (Simple): one compact control — Play when stopped / paused, Pause when running.</summary>
    public RelayCommand TogglePlayCommand { get; }

    /// <summary>6.5-m3 (Simple header menu): choose the interface (same path as the selector).</summary>
    public RelayCommand<NetworkAdapterInfo> SelectAdapterCommand { get; }

    /// <summary>"▶" / "❚❚" glyph of the compact control, with <see cref="RunText"/> as its tooltip.</summary>
    public string TogglePlayGlyph => _run == PulsatorRunState.Running ? "❚❚" : "▶";

    /// <summary>6.5-m2: the resolution / discovery state (diagnostics, tests).</summary>
    public PulsatorTargets Targets => _targets;

    /// <summary>6.5-m2: an alarm was raised or ended (opt-in alerts; the application may notify, restrained).</summary>
    public event EventHandler<PulsatorAlertEventArgs>? AlertChanged;

    internal void RaiseAlert(PulsatorSlotViewModel slot, PulsatorAlertTransition transition) =>
        AlertChanged?.Invoke(this, new PulsatorAlertEventArgs(slot, transition));

    /// <summary>The Simple lifeline always shows the last 60 s (presentation only).</summary>
    public TimeSpan LifelineSpan { get; } = TimeSpan.FromSeconds(60);

    public TimeSpan ChartNow => _clock.Elapsed;

    public PulsatorSlotViewModel Gateway => Slots[0];

    public PulsatorSlotViewModel Upstream => Slots[1];

    public PulsatorSlotViewModel Internet => Slots[2];

    /// <summary>Configuration changed (interface, a slot edited): the application saves the Pulsator layout.</summary>
    public event EventHandler? ConfigChanged;

    // ----- Commands -------------------------------------------------------------------------------------------------

    public void Play()
    {
        if (_adapterId is null || _disposed)
        {
            return;
        }

        if (_run != PulsatorRunState.Running)
        {
            RecordEvent(ChartEventKind.UserAction, _run == PulsatorRunState.Paused ? "Resumed by the user" : "Started by the user");
        }

        _run = PulsatorRunState.Running;
        RaiseRun();
        SyncSlots();
    }

    /// <summary>Pause: the leases stay (consumer pause): nothing is attributed to this Pulsator; other consumers continue.</summary>
    public void Pause()
    {
        if (_run != PulsatorRunState.Running)
        {
            return;
        }

        _run = PulsatorRunState.Paused;
        RecordEvent(ChartEventKind.UserAction, "Paused by the user");
        EndOutageObservation(_clock.Elapsed, "monitoring paused");
        RaiseRun();
        SyncSlots();
    }

    /// <summary>Stop: every lease is released (the shared streams stop if this was their last consumer).</summary>
    public void Stop()
    {
        if (_run != PulsatorRunState.Stopped)
        {
            RecordEvent(ChartEventKind.UserAction, "Stopped by the user");
        }

        if (_run != PulsatorRunState.Stopped)
        {
            EndOutageObservation(_clock.Elapsed, "monitoring stopped");
        }

        _run = PulsatorRunState.Stopped;
        _lastObservation = null; // m3.1: the next Play observes from a new baseline
        _targets.Reset(); // m2: resolution / discovery cancelled; the next Play starts again
        RaiseRun();
        SyncSlots();
    }

    /// <summary>6.5-m2: explicit new discovery of the upstream hop (only while monitoring runs).</summary>
    public void Rediscover()
    {
        if (_run == PulsatorRunState.Running)
        {
            _targets.Rediscover();
            SyncSlots();
        }
    }

    private void RaiseRun()
    {
        OnPropertyChanged(nameof(RunState));
        OnPropertyChanged(nameof(RunText));
        OnPropertyChanged(nameof(TogglePlayGlyph));
        PlayCommand.RaiseCanExecuteChanged();
        PauseCommand.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();
        RediscoverCommand.RaiseCanExecuteChanged();
        TogglePlayCommand.RaiseCanExecuteChanged();
    }

    // ----- Tick (application UI tick) -------------------------------------------------------------------------------

    /// <summary>Re-reads the interface state in the background (bounded rate) and keeps the probes in step.</summary>
    public void Tick()
    {
        if (_disposed)
        {
            return;
        }

        var now = _clock.Elapsed;
        if (_reading is { IsCompleted: true } done)
        {
            _reading = null;
            var (snapshot, wifi) = done.IsCompletedSuccessfully ? done.Result : (null, null);
            if (snapshot is null && _snapshot is not null && _run == PulsatorRunState.Running)
            {
                // m3.2: the interface vanished from this read — re-read Windows' adapter list now (passive, no traffic)
                // so an adapter that was disabled / removed is told apart from a down link without the 5 s list delay.
                RefreshAdapters();
            }

            if (snapshot != _snapshot)
            {
                _snapshot = snapshot;
                OnPropertyChanged(nameof(AdapterText));
            }

            Observe(snapshot, wifi, now);
        }

        if (_reading is null && _adapterId is { } id && Services.Reader is { } reader && (_lastRead is not { } last || now - last >= Services.ReadInterval))
        {
            _lastRead = now;
            var wireless = _adapter?.Kind == AdapterKind.WiFi && _run != PulsatorRunState.Stopped ? Services.Wireless : null;
            _reading = Task.Run(() => (reader.Read(id), ReadWifi(wireless, id))); // passive OS reads, never a probe
        }

        if (_interfaces.Poll() is { } adapters)
        {
            ApplyAdapters(adapters); // r2: interfaces appearing or going away are offered without reopening
        }

        SyncSlots();
        FlushEvents();
        if (Recorder.IsRecording)
        {
            Recorder.Tick();
            RaiseRecording();
        }

        OnPropertyChanged(nameof(ChartNow));
        if (HasOutage)
        {
            OnPropertyChanged(nameof(LatencyCaption));
            OnPropertyChanged(nameof(OutageText)); // the open duration counts up
            OnPropertyChanged(nameof(OutageToolTip));
        }
        if (_viewport.IsLive)
        {
            OnPropertyChanged(nameof(RangeStart)); // live: the displayed range follows; frozen: it does not move
            OnPropertyChanged(nameof(RangeEnd));
        }
    }

    private void SyncSlots()
    {
        var running = _run != PulsatorRunState.Stopped && _adapterId is not null;
        var active = _run == PulsatorRunState.Running && _adapterId is not null; // only an active Pulsator resolves / discovers
        var source = _snapshot?.PrimaryAddress?.Address;
        _targets.Collect();
        var context = source is null || _adapterId is null ? null : new PulsatorContextKey(_adapterId, source.ToString(), _snapshot?.InterfaceIndex);
        var internet = _targets.Resolve(Internet.Config, context, _snapshot, active, null, null);
        var gateway = _targets.Resolve(Gateway.Config, context, _snapshot, active, internet, null);
        var routeGateway = Gateway.Config.Protocol == ProbeProtocol.IcmpEcho
            ? gateway
            : _targets.Resolve(PulsatorSlotConfig.Default(PulsatorSlotKind.Gateway), context, _snapshot, active, internet, null);
        var upstream = _targets.Resolve(Upstream.Config, context, _snapshot, active, internet, routeGateway);
        var name = _adapter?.Name ?? _adapterId ?? string.Empty;
        Gateway.Sync(running, _run == PulsatorRunState.Paused, _adapterId ?? string.Empty, name, source, gateway);
        Upstream.Sync(running, _run == PulsatorRunState.Paused, _adapterId ?? string.Empty, name, source, upstream);
        Internet.Sync(running, _run == PulsatorRunState.Paused, _adapterId ?? string.Empty, name, source, internet);
        OnPropertyChanged(nameof(InternetLatencyText));
        OnPropertyChanged(nameof(InternetLatencyValue));
        OnPropertyChanged(nameof(InternetLatencyUnit));
    }

    /// <summary>
    /// m2 data for the m3 Simple view: the single latency shown is the Internet probe's current RTT (never an average across
    /// dissimilar targets); "—" when unavailable or stale.
    /// </summary>
    public string InternetLatencyText => Internet.CurrentText;

    /// <summary>m3.2 (Simple): the numeral of <see cref="InternetLatencyText"/> ("8", "—", "lost").</summary>
    public string InternetLatencyValue => InternetLatencyText.EndsWith(" ms", StringComparison.Ordinal) ? InternetLatencyText[..^3] : InternetLatencyText;

    /// <summary>m3.2 (Simple): "ms" beside a measured value only.</summary>
    public string InternetLatencyUnit => InternetLatencyText.EndsWith(" ms", StringComparison.Ordinal) ? "ms" : string.Empty;

    /// <summary>m3.2 (Simple): caption under the numeral — the open outage first, else "INTERNET".</summary>
    public string LatencyCaption => _outages.Current is not null ? OutageText : "INTERNET";

    internal void OnSlotConfigChanged(PulsatorSlotViewModel slot)
    {
        ConfigChanged?.Invoke(this, EventArgs.Empty);
        SyncSlots();
    }

    /// <summary>Refreshes the interface choices (adapters that are up first; the selected one is always kept).</summary>
    public void RefreshAdapters() => ApplyAdapters(_interfaces.ReadNow());

    private void ApplyAdapters(IReadOnlyList<NetworkAdapterInfo> adapters)
    {
        // r5.1 (BUG-04): every interface is offered, up ones first (an adapter plugged without link was never listed, unlike
        // what this method's description promised); the selected one is always kept.
        var wanted = adapters.OrderByDescending(a => a.IsUp).ToList();

        // r5.4 (blank selector): the selector matches its value exactly, while this model matches ids without case. Use
        // the adapter's own id (canonical spelling), and keep a selected adapter that is missing from this read (last
        // known) so the selector never shows an empty box while the status names the interface.
        var match = wanted.FirstOrDefault(a => string.Equals(a.Id, _adapterId, StringComparison.OrdinalIgnoreCase));
        if (match is not null && !string.Equals(match.Id, _adapterId, StringComparison.Ordinal))
        {
            _adapterId = match.Id;
            _interfaces.Select(match.Id);
        }
        else if (match is null && _interfaces.Adapter is { } lastKnown
                 && string.Equals(lastKnown.Id, _adapterId, StringComparison.OrdinalIgnoreCase))
        {
            wanted.Add(lastKnown);
        }

        if (!AdapterChoices.SequenceEqual(wanted))
        {
            AdapterChoices.Clear();
            foreach (var adapter in wanted)
            {
                AdapterChoices.Add(adapter);
            }

        }

        OnPropertyChanged(nameof(AdapterId)); // the selector shows the selection again (list rebuilt or id respelled)
        OnPropertyChanged(nameof(SelectedAdapterChoice));
        _adapter = adapters.FirstOrDefault(a => string.Equals(a.Id, _adapterId, StringComparison.OrdinalIgnoreCase))
                   ?? (_adapter is { } previous && string.Equals(previous.Id, _adapterId, StringComparison.OrdinalIgnoreCase) ? previous : null);
        _listed = match is not null; // m3.1: listed by Windows in this read (the last-known adapter is kept for its name)
        OnPropertyChanged(nameof(AdapterText));
        OnPropertyChanged(nameof(Title));
        PlayCommand.RaiseCanExecuteChanged();
    }

    // ----- Persistence ----------------------------------------------------------------------------------------------

    public JsonObject ToJson()
    {
        var node = new JsonObject
        {
            ["id"] = InstanceId.ToString("N"),
            ["adapterId"] = _adapterId,
            ["slots"] = new JsonArray(Slots.Select(s => (JsonNode)s.Config.ToJson()).ToArray()),
            ["plotted"] = new JsonObject { ["gateway"] = Gateway.IsPlotted, ["upstream"] = Upstream.IsPlotted, ["internet"] = Internet.IsPlotted },
        };
        WindowState.WriteTo(node); // 6.5-r2: the common window contract (pinned, bounds, hidden, minimised…)
        return ModuleStateVersion.Stamp(node);
    }

    /// <summary>
    /// Restores a saved Pulsator (stopped: monitoring never resumes by itself). Invalid parts fall back to defaults.
    /// 6.5-r2: state version 0 (6.5-m1 / r1, no version key) and 1 are read with the common window contract; a window-only
    /// Pulsator is always restored as a detached window.
    /// </summary>
    public static PulsatorViewModel? FromJson(JsonNode? node, PulsatorServices services)
    {
        if (node is not JsonObject o || o["id"] is not JsonValue idValue || !idValue.TryGetValue(out string? idText) || !Guid.TryParse(idText, out var id))
        {
            return null;
        }

        var adapterId = o["adapterId"] is JsonValue a && a.TryGetValue(out string? adapter) ? adapter : null;
        var slots = new List<PulsatorSlotConfig>();
        var saved = o["slots"] as JsonArray;
        foreach (var kind in new[] { PulsatorSlotKind.Gateway, PulsatorSlotKind.Upstream, PulsatorSlotKind.Internet })
        {
            var match = saved?.OfType<JsonObject>().FirstOrDefault(s => s["kind"] is JsonValue k && k.TryGetValue(out string? text) && text == kind.ToString());
            slots.Add(PulsatorSlotConfig.FromJson(kind, match));
        }

        var vm = new PulsatorViewModel(id, adapterId, services, slots);
        if (o["plotted"] is JsonObject plotted) // m3.1: Advanced chart filter (absent → all three shown)
        {
            static bool Shown(JsonObject p, string key) => p[key] is not JsonValue v || !v.TryGetValue(out bool b) || b;
            vm.Gateway.IsPlotted = Shown(plotted, "gateway");
            vm.Upstream.IsPlotted = Shown(plotted, "upstream");
            vm.Internet.IsPlotted = Shown(plotted, "internet");
        }

        vm.ApplyWindowState(ModuleWindowState.ReadFrom(o, ModuleWindowState.Window, out _).SavedBeforeModes()); // r5.2: legacy → Advanced
        return vm;
    }

    /// <summary>Close: monitoring of this Pulsator stops (asks first while it runs).</summary>
    protected override bool TryPrepareClose() =>
        _run == PulsatorRunState.Stopped
        || Services.Confirm($"Close this Pulsator ({_adapter?.Name ?? "no interface"})? Its monitoring stops; its probe settings are discarded.");

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Recorder.Stop("Pulsator closed"); // bounded: queued to the shared writer, which finalizes in order
        _disposed = true;
        Services.Pulse.SystemPowerChanged -= OnPowerChanged;
        PropertyChanged -= OnOwnPropertyChanged;
        _targets.Dispose();
        foreach (var slot in Slots)
        {
            slot.Release();
        }

        _interfaces.Dispose();
    }
}

/// <summary>6.5-m2: an alarm raised or ended on one probe.</summary>
public sealed class PulsatorAlertEventArgs(PulsatorSlotViewModel slot, PulsatorAlertTransition transition) : EventArgs
{
    public PulsatorSlotViewModel Slot { get; } = slot;

    public PulsatorAlertTransition Transition { get; } = transition;
}
