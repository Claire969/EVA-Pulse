using System.Globalization;
using EvaPulse.Core.AccessPoints;
using EvaPulse.Core.Models;

namespace EvaPulse.Presentation.Workspace;

/// <summary>State of the periodic Wi-Fi read, shown by the thin strip at the top of the module.</summary>
public enum ReadCycleState
{
    /// <summary>No reads (not a Wi-Fi adapter).</summary>
    Idle,

    /// <summary>Last read succeeded; the strip fills toward the next scheduled read.</summary>
    Waiting,

    /// <summary>A read is taking longer than expected.</summary>
    Reading,

    /// <summary>The last read failed; the values shown are from the last successful read.</summary>
    Error,

    /// <summary>No successful read for several intervals.</summary>
    Stale,
}

/// <summary>One row of the AP History window (a connected BSSID of this session). Updated in place.</summary>
public sealed class AccessPointHistoryRow : ObservableObject
{
    private string _name = string.Empty;
    private string _vendor = string.Empty;
    private string _bandChannel = Format.None;
    private string _ssid = Format.None;
    private string _firstSeen = Format.None;
    private string _lastSeen = Format.None;
    private int _associations;
    private string _strongest = Format.None;
    private string _mean = Format.None;
    private string _reads = "0";
    private bool _isCurrent;
    private WifiBandKind _band;

    internal AccessPointHistoryRow(string bssid, string bssidDisplay)
    {
        Bssid = bssid;
        BssidDisplay = bssidDisplay;
    }

    public string Bssid { get; }

    public string BssidDisplay { get; }

    public string Name { get => _name; internal set => SetProperty(ref _name, value); }

    public string Vendor { get => _vendor; internal set => SetProperty(ref _vendor, value); }

    public string Ssid { get => _ssid; internal set => SetProperty(ref _ssid, value); }

    public string BandChannel { get => _bandChannel; internal set => SetProperty(ref _bandChannel, value); }

    /// <summary>Band of the last read, for the coloured badge.</summary>
    public WifiBandKind Band { get => _band; internal set => SetProperty(ref _band, value); }

    public string FirstSeen { get => _firstSeen; internal set => SetProperty(ref _firstSeen, value); }

    public string LastSeen { get => _lastSeen; internal set => SetProperty(ref _lastSeen, value); }

    /// <summary>Times this BSSID became the connected AP in the session (first association, AP change, reconnection).</summary>
    public int Associations { get => _associations; internal set => SetProperty(ref _associations, value); }

    /// <summary>Strongest measured RSSI, or the strongest estimated one marked "est.", or "—".</summary>
    public string Strongest { get => _strongest; internal set => SetProperty(ref _strongest, value); }

    /// <summary>Arithmetic mean of dBm values (measured, or estimated marked "est."), or "—".</summary>
    public string Mean { get => _mean; internal set => SetProperty(ref _mean, value); }

    /// <summary>"34 (30 measured, 4 missing)".</summary>
    public string Reads { get => _reads; internal set => SetProperty(ref _reads, value); }

    public bool IsCurrent { get => _isCurrent; internal set => SetProperty(ref _isCurrent, value); }
}

/// <summary>Wi-Fi band of a connection, for the coloured band badge. Identifies the band; it is not a quality judgement.</summary>
public enum WifiBandKind
{
    None,
    Ghz2_4,
    Ghz5,
    Ghz6,
}

/// <summary>Colour of the signal indicator. About signal strength only — not network health.</summary>
public enum SignalLevel
{
    None,
    Poor,
    Fair,
    Good,
}

/// <summary>
/// Module 01 — Access Point: identity of the connected access point (alias, manufacturer, BSSID, SSID),
/// signal (quality %, RSSI, band, channel) and AP changes.
/// </summary>
/// <remarks>
/// Fed by the Wi-Fi samples the main view model already reads about once per second (no active scan, no
/// network work on the UI thread). Thresholds: quality ≥ 70 % good (green), 40–69 % fair (amber),
/// below 40 % poor (red).
/// </remarks>
public sealed partial class AccessPointModuleViewModel : HostedModule
{
    public const int GoodQuality = 70;
    public const int FairQuality = 40;

    /// <summary>How long the AP-change notification stays visible.</summary>
    public static readonly TimeSpan NotificationDuration = TimeSpan.FromSeconds(5);

    private readonly AccessPointDirectory _directory;
    private readonly RoamingTracker _tracker = new();
    private readonly AccessPointSessionHistory _history = new();
    private long _historyVersion = -1;
    private readonly TimeProvider _time;

    private AccessPointRecord? _record;
    private string _displayName = "No access point";
    private string _automaticName = string.Empty;
    private bool _hasAlias;
    private string _manufacturer = Format.None;
    private string? _manufacturerNote;
    private string _bssid = Format.None;
    private string _ssid = Format.None;
    private double? _quality;
    private string _qualityText = Format.None;
    private SignalLevel _level;
    private string _rssiText = Format.None;
    private WifiBandKind _band;
    private string _qualityChangedText = Format.None;
    private string _rssiChangedText = Format.None;
    private int? _lastQualitySample;
    private int? _lastRssiSample;
    private string? _rssiBadge;
    private string? _rssiNote;
    private string _bandChannel = Format.None;
    private string? _statusText = "Waiting for Wi-Fi information…";
    private bool _isConnected;
    private string _apChangesText = "0";
    private string _lastChangeText = Format.None;
    private string _updatedText = Format.None;
    private string? _notification;
    private DateTimeOffset? _notificationUntil;
    private bool _isEditing;
    private string _aliasDraft = string.Empty;
    private DockZone _zone;
    private SignalStyle _style;
    private bool _soundEnabled;
    private int _refreshSeconds;
    private double _readProgress;
    private ReadCycleState _readState = ReadCycleState.Idle;
    private string _readStateText = string.Empty;
    private string? _notificationTime;
    private bool _showManufacturer;

    public AccessPointModuleViewModel(AccessPointDirectory directory, WorkspaceLayout layout, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(layout);
        _directory = directory;
        _time = time ?? TimeProvider.System;
        _zone = layout.AccessPointZone;
        _style = layout.AccessPointStyle;
        _soundEnabled = layout.AccessPointSound;
        _refreshSeconds = layout.AccessPointRefreshSeconds;
        _sourceAdapterId = layout.AccessPointAdapterId; // r5.2.1: null = Auto

        BeginRenameCommand = new RelayCommand(BeginRename, () => _record is not null && !IsEditing);
        SaveAliasCommand = new RelayCommand(SaveAlias, () => IsEditing);
        CancelRenameCommand = new RelayCommand(() => IsEditing = false, () => IsEditing);
        ClearAliasCommand = new RelayCommand(() => ApplyAlias(null), () => _record is { Alias: not null });
        UseBarCommand = new RelayCommand(() => Style = SignalStyle.Bar, () => Style != SignalStyle.Bar);
        UseGaugeCommand = new RelayCommand(() => Style = SignalStyle.Gauge, () => Style != SignalStyle.Gauge);
        ToggleSoundCommand = new RelayCommand(() => SoundEnabled = !SoundEnabled);
        DismissNotificationCommand = new RelayCommand(() => ClearNotification());
        ShowHistoryCommand = new RelayCommand(() => HistoryRequested?.Invoke(this, EventArgs.Empty));
        ShowVendorDatabaseCommand = new RelayCommand(() => VendorDatabaseRequested?.Invoke(this, EventArgs.Empty));
        Refresh1Command = new RelayCommand(() => RefreshSeconds = 1, () => RefreshSeconds != 1);
        Refresh2Command = new RelayCommand(() => RefreshSeconds = 2, () => RefreshSeconds != 2);
        Refresh5Command = new RelayCommand(() => RefreshSeconds = 5, () => RefreshSeconds != 5);
        Refresh10Command = new RelayCommand(() => RefreshSeconds = 10, () => RefreshSeconds != 10);
    }


    /// <summary>The user asked for the AP History window.</summary>
    public event EventHandler? HistoryRequested;

    /// <summary>The user asked about the manufacturer database (module menu): the banner is shown again.</summary>
    public event EventHandler? VendorDatabaseRequested;

    /// <summary>✕ / Close (Phase 6.2.2: same as <see cref="HostedModule.CloseCommand"/>): the module is closed, its
    /// palette tile becomes available, its options and placement are kept; shared Wi-Fi monitoring continues.</summary>
    public RelayCommand HideCommand => CloseCommand;

    public RelayCommand ShowHistoryCommand { get; }

    public RelayCommand ShowVendorDatabaseCommand { get; }

    public RelayCommand Refresh1Command { get; }

    public RelayCommand Refresh2Command { get; }

    public RelayCommand Refresh5Command { get; }

    public RelayCommand Refresh10Command { get; }

    /// <summary>Seconds between Wi-Fi reads (1, 2, 5 or 10). Changing it never restarts monitoring probes.</summary>
    public int RefreshSeconds
    {
        get => _refreshSeconds;
        set
        {
            if (!WorkspaceLayout.RefreshOptions.Contains(value) || !SetProperty(ref _refreshSeconds, value))
            {
                return;
            }

            Refresh1Command.RaiseCanExecuteChanged();
            Refresh2Command.RaiseCanExecuteChanged();
            Refresh5Command.RaiseCanExecuteChanged();
            Refresh10Command.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(RefreshText));
            OptionsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public string RefreshText => string.Create(CultureInfo.InvariantCulture, $"Wi-Fi read every {RefreshSeconds} s");

    /// <summary>0 → 1 toward the next scheduled read (thin strip at the top of the module).</summary>
    public double ReadProgress { get => _readProgress; private set => SetProperty(ref _readProgress, value); }

    public ReadCycleState ReadState { get => _readState; private set => SetProperty(ref _readState, value); }

    /// <summary>Tooltip of the strip: what the state means and when the last successful read happened.</summary>
    public string ReadStateText { get => _readStateText; private set => SetProperty(ref _readStateText, value); }

    /// <summary>Time of the AP change shown in the notification.</summary>
    public string? NotificationTime { get => _notificationTime; private set => SetProperty(ref _notificationTime, value); }

    /// <summary>Manufacturer shown next to the name only when the name does not already contain it (an alias).</summary>
    public bool ShowManufacturer { get => _showManufacturer; private set => SetProperty(ref _showManufacturer, value); }

    /// <summary>Connected BSSIDs of this session (AP History window).</summary>
    public System.Collections.ObjectModel.ObservableCollection<AccessPointHistoryRow> HistoryRows { get; } = [];

    /// <summary>
    /// Read-cycle display, computed by the main view model from its read schedule (monotonic clock):
    /// progress toward the next read, state, and the time of the last successful read.
    /// </summary>
    public void SetReadCycle(double progress, ReadCycleState state, DateTimeOffset? lastSuccessUtc)
    {
        var clamped = Math.Clamp(progress, 0, 1);
        if (Math.Abs(clamped - ReadProgress) >= 0.01 || clamped is 0 or 1)
        {
            ReadProgress = clamped;
        }

        ReadState = state;
        var last = lastSuccessUtc is { } t ? Format.LocalTime(t) : "none yet";
        ReadStateText = state switch
        {
            ReadCycleState.Idle => "No Wi-Fi reads: the monitored adapter is not wireless.",
            ReadCycleState.Reading => $"Reading Wi-Fi information… Last successful read: {last}.",
            ReadCycleState.Error => $"The last Wi-Fi read failed; values are from the last successful read ({last}).",
            ReadCycleState.Stale => $"No successful Wi-Fi read for several intervals; values may be out of date (last: {last}).",
            _ => $"{RefreshText}. Last successful read: {last}. Windows may return a cached value between scans.",
        };
    }

    /// <summary>Renames a BSSID of the history (AP History window). Returns false when nothing changed.</summary>
    public bool Rename(string bssid, string? alias)
    {
        if (_directory.Find(bssid) is { } existing && string.Equals(alias?.Trim(), existing.AutomaticName, StringComparison.Ordinal))
        {
            alias = null; // typing the automatic name back restores it
        }

        if (!_directory.SetAlias(bssid, alias))
        {
            return false;
        }

        if (_record is not null)
        {
            _record = _directory.Find(_record.Bssid);
            ShowIdentity();
        }

        RefreshHistory(force: true);
        DirectoryChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Style or sound changed: the layout must be saved.</summary>
    public event EventHandler? OptionsChanged;

    /// <summary>A record was created or renamed: the "accessPoints" section must be saved.</summary>
    public event EventHandler? DirectoryChanged;

    /// <summary>An AP change was observed (for the event log and the optional sound).</summary>
    public event EventHandler<AccessPointChange>? ApChanged;

    public override string Id => WorkspaceLayout.AccessPointModuleId;

    public override string TypeId => WorkspaceLayout.AccessPointModuleId;

    public override string Title => "WiFi Comms"; // r5.3 display name (type id "accessPoint" unchanged)

    public RelayCommand BeginRenameCommand { get; }

    public RelayCommand SaveAliasCommand { get; }

    public RelayCommand CancelRenameCommand { get; }

    public RelayCommand ClearAliasCommand { get; }

    public RelayCommand UseBarCommand { get; }

    public RelayCommand UseGaugeCommand { get; }

    public RelayCommand ToggleSoundCommand { get; }

    public RelayCommand DismissNotificationCommand { get; }

    // ----- Identity -----------------------------------------------------------------------------------------

    /// <summary>Alias, or the automatic name ("Ruckus AP 01").</summary>
    public string DisplayName { get => _displayName; private set => SetProperty(ref _displayName, value); }

    /// <summary>Automatic name, shown under an alias so the original identity stays visible.</summary>
    public string AutomaticName { get => _automaticName; private set => SetProperty(ref _automaticName, value); }

    public bool HasAlias { get => _hasAlias; private set => SetProperty(ref _hasAlias, value); }

    public string Manufacturer { get => _manufacturer; private set => SetProperty(ref _manufacturer, value); }

    /// <summary>Why the manufacturer is what it is (registered organization, local address, no database).</summary>
    public string? ManufacturerNote { get => _manufacturerNote; private set => SetProperty(ref _manufacturerNote, value); }

    /// <summary>Original BSSID, never altered by renaming.</summary>
    public string Bssid { get => _bssid; private set => SetProperty(ref _bssid, value); }

    public string Ssid { get => _ssid; private set => SetProperty(ref _ssid, value); }

    // ----- Signal -------------------------------------------------------------------------------------------

    /// <summary>Signal quality 0–100 shown by the bar and the gauge; null when unavailable.</summary>
    public double? Quality { get => _quality; private set => SetProperty(ref _quality, value); }

    public string QualityText { get => _qualityText; private set => SetProperty(ref _qualityText, value); }

    public SignalLevel Level { get => _level; private set => SetProperty(ref _level, value); }

    public string RssiText { get => _rssiText; private set => SetProperty(ref _rssiText, value); }

    /// <summary>"estimated" when Windows gave no RSSI and it was derived from the quality.</summary>
    public string? RssiBadge { get => _rssiBadge; private set => SetProperty(ref _rssiBadge, value); }

    public string? RssiNote { get => _rssiNote; private set => SetProperty(ref _rssiNote, value); }

    public string BandChannel { get => _bandChannel; private set => SetProperty(ref _bandChannel, value); }

    /// <summary>Band of the current connection, for the coloured band badge (identification only, not a quality judgement).</summary>
    public WifiBandKind Band { get => _band; private set => SetProperty(ref _band, value); }

    /// <summary>
    /// Where the percentage comes from. Shown in Details because the % (Windows link quality) and the dBm (driver RSSI)
    /// are two separate readings that Windows may refresh at different moments.
    /// </summary>
    public const string SignalSourceNote =
        "% = link quality reported by Windows; dBm = RSSI read separately. Windows may refresh them at different moments, so the % (and the needle) can stay still while the dBm moves.";

    /// <summary>Local time the reported quality % last changed value (diagnostics: compare with <see cref="RssiChangedText"/>).</summary>
    public string QualityChangedText { get => _qualityChangedText; private set => SetProperty(ref _qualityChangedText, value); }

    /// <summary>Local time the reported RSSI last changed value.</summary>
    public string RssiChangedText { get => _rssiChangedText; private set => SetProperty(ref _rssiChangedText, value); }

    /// <summary>Explanation when there is nothing to show (not connected, not Wi-Fi, hidden by Windows).</summary>
    public string? StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }

    public bool IsConnected { get => _isConnected; private set => SetProperty(ref _isConnected, value); }

    /// <summary>Time of the last Wi-Fi sample, to check the refresh cadence.</summary>
    public string UpdatedText { get => _updatedText; private set => SetProperty(ref _updatedText, value); }

    // ----- AP changes ---------------------------------------------------------------------------------------

    public string ApChangesText { get => _apChangesText; private set => SetProperty(ref _apChangesText, value); }

    public string LastChangeText { get => _lastChangeText; private set => SetProperty(ref _lastChangeText, value); }

    /// <summary>Temporary message shown after an AP change; null when hidden.</summary>
    public string? Notification { get => _notification; private set => SetProperty(ref _notification, value); }

    public int ApChanges => _tracker.ApChanges;

    // ----- Rename -------------------------------------------------------------------------------------------

    public bool IsEditing
    {
        get => _isEditing;
        set
        {
            if (SetProperty(ref _isEditing, value))
            {
                RefreshCommands();
            }
        }
    }

    public string AliasDraft { get => _aliasDraft; set => SetProperty(ref _aliasDraft, value); }

    // ----- Placement and options ----------------------------------------------------------------------------

    public override DockZone Zone
    {
        get => _zone;
        set
        {
            if (SetProperty(ref _zone, value))
            {
                OnPlacementChanged();
            }
        }
    }

    protected override void OnPlacementChanged()
    {
    }

    /// <summary>Phase 6.3.1: compact AP (details hide below 300 × 330, gauge shrinks below 240 × 260).</summary>
    protected override WidgetMetrics DeclaredMetrics => new(240, 200, 300, 330);

    /// <summary>r5.2: Simple (the signal dial) / Advanced (every detail and history).</summary>
    public override bool SupportsPresentationModes => true;

    private int? _rssiDbm;

    /// <summary>r5.2: received signal strength (driver RSSI, dBm), or null when Windows gives none. Not the quality %.</summary>
    public int? RssiDbm
    {
        get => _rssiDbm;
        private set
        {
            if (SetProperty(ref _rssiDbm, value))
            {
                OnPropertyChanged(nameof(SignalFraction));
                OnPropertyChanged(nameof(RssiValueText));
                OnPropertyChanged(nameof(HasRssi));
            }
        }
    }

    public bool HasRssi => _rssiDbm is not null;

    /// <summary>Dial position: −90 dBm (empty) … −30 dBm (full), linear in dBm; 0 when there is no RSSI.</summary>
    public double SignalFraction => SignalFractionOf(_rssiDbm);

    /// <summary>Dial position of an RSSI: −90 dBm → 0, −30 dBm → 1, linear; null → 0.</summary>
    public static double SignalFractionOf(int? dbm) => dbm is { } v ? Math.Clamp((v + 90) / 60.0, 0, 1) : 0;

    /// <summary>The number shown in the dial ("−54"), or "—".</summary>
    public string RssiValueText => _rssiDbm is { } dbm ? dbm.ToString(CultureInfo.InvariantCulture) : "—";

    public SignalStyle Style
    {
        get => _style;
        set
        {
            if (SetProperty(ref _style, value))
            {
                OnPropertyChanged(nameof(IsGauge));
                UseBarCommand.RaiseCanExecuteChanged();
                UseGaugeCommand.RaiseCanExecuteChanged();
                OptionsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public bool IsGauge => Style == SignalStyle.Gauge;

    public bool SoundEnabled
    {
        get => _soundEnabled;
        set
        {
            if (SetProperty(ref _soundEnabled, value))
            {
                OptionsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    // ----- Updates ------------------------------------------------------------------------------------------

    /// <summary>
    /// Applies a new Wi-Fi sample. <paramref name="wifi"/> null means "not read yet";
    /// <paramref name="isWifiAdapter"/> false means there is no Wi-Fi source to read (r5.2.1: see <see cref="Source"/>).
    /// </summary>
    public void Update(WifiInfo? wifi, bool isWifiAdapter)
    {
        var now = _time.GetUtcNow();
        if (!isWifiAdapter)
        {
            ShowNothing(NoSourceStatus); // r5.2.1: the AP reads its own Wi-Fi source, never the Classic adapter
            return;
        }

        if (wifi is null)
        {
            ShowNothing("Waiting for Wi-Fi information…");
            return;
        }

        UpdatedText = Format.LocalTime(now);
        switch (wifi.Status)
        {
            case WifiStatus.Connected:
                break;
            case WifiStatus.NotConnected:
                Track(null, now);
                ShowNothing("Not connected to a wireless network.");
                RefreshHistory(force: true);
                return;
            default:
                // No information is not a disconnection: the tracker is not told anything.
                ShowNothing(wifi.Message ?? "Wi-Fi details are not available.");
                return;
        }

        var bssid = wifi.Bssid.HasValue ? wifi.Bssid.Value : null;
        var ssid = wifi.Ssid.HasValue ? wifi.Ssid.Value : null;
        if (MacAddress.TryParse(bssid, out _))
        {
            Track(bssid, now, ssid);
            _history.Read(bssid!, wifi, now);
        }

        // Connected without a usable BSSID: identity unknown, but this is not a disconnection.

        _record = _directory.Find(bssid);
        IsConnected = true;
        StatusText = _record is null ? "Windows did not report the access point address (BSSID)." : null;
        Ssid = string.IsNullOrEmpty(ssid) ? Format.None : ssid;
        ShowIdentity();

        if (wifi.SignalQualityPercent.HasValue)
        {
            var q = Math.Clamp(wifi.SignalQualityPercent.Value, 0, 100);
            if (_lastQualitySample != q)
            {
                _lastQualitySample = q;
                QualityChangedText = Format.LocalTime(now);
            }

            Quality = q;
            QualityText = string.Create(CultureInfo.InvariantCulture, $"{q} %");
            Level = LevelOf(q);
        }
        else
        {
            Quality = null;
            QualityText = Format.None;
            Level = SignalLevel.None;
        }

        var rssi = Format.ReadingOf(wifi.RssiDbm, v => string.Create(CultureInfo.InvariantCulture, $"{v} dBm"));
        int? rssiSample = wifi.RssiDbm.HasValue ? wifi.RssiDbm.Value : null;
        if (rssiSample is not null && _lastRssiSample != rssiSample)
        {
            _lastRssiSample = rssiSample;
            RssiChangedText = Format.LocalTime(now);
        }

        RssiText = rssi.Text;
        RssiDbm = rssiSample;
        RssiBadge = rssi.IsEstimated ? "estimated" : null;
        RssiNote = rssi.Note;

        Band = wifi.Band.HasValue ? BandKindOf(wifi.Band.Value) : WifiBandKind.None;
        var band = wifi.Band.HasValue ? WifiFacts.BandName(wifi.Band.Value) : null;
        var channel = wifi.Channel.HasValue ? string.Create(CultureInfo.InvariantCulture, $"ch {wifi.Channel.Value}") : null;
        BandChannel = (band, channel) switch
        {
            (null, null) => Format.None,
            (null, _) => channel!,
            (_, null) => band!,
            _ => $"{band} · {channel}",
        };
        RefreshCommands();
        RefreshHistory(force: false);
    }

    /// <summary>Called on every UI tick: hides the notification after <see cref="NotificationDuration"/>.</summary>
    public void Tick()
    {
        if (_notificationUntil is { } until && _time.GetUtcNow() >= until)
        {
            ClearNotification();
        }
    }

    /// <summary>Another adapter is monitored: the AP-change count starts again.</summary>
    public void ResetTracking()
    {
        _tracker.Reset();
        _history.Clear();
        _record = null;
        ClearNotification();
        ApChangesText = "0";
        LastChangeText = Format.None;
        _lastQualitySample = null;
        _lastRssiSample = null;
        QualityChangedText = Format.None;
        RssiChangedText = Format.None;
        ShowNothing("Waiting for Wi-Fi information…");
        RefreshHistory(force: true);
    }

    /// <summary>The manufacturer database was (re)loaded: names of records seen without it are resolved.</summary>
    public void RefreshIdentity()
    {
        if (_record is not null)
        {
            _record = _directory.Find(_record.Bssid);
            ShowIdentity();
        }

        RefreshHistory(force: true);
    }

    /// <summary>Maps the Core band to the badge kind.</summary>
    public static WifiBandKind BandKindOf(WifiBand band) => band switch
    {
        WifiBand.Band2_4GHz => WifiBandKind.Ghz2_4,
        WifiBand.Band5GHz => WifiBandKind.Ghz5,
        WifiBand.Band6GHz => WifiBandKind.Ghz6,
        _ => WifiBandKind.None,
    };

    public static SignalLevel LevelOf(int quality) => quality switch
    {
        >= GoodQuality => SignalLevel.Good,
        >= FairQuality => SignalLevel.Fair,
        _ => SignalLevel.Poor,
    };

    private void Track(string? bssid, DateTimeOffset now, string? ssid = null)
    {
        var change = _tracker.Observe(bssid, now);
        if (change is null)
        {
            return;
        }

        if (change.NewBssid is not null && _directory.Observe(change.NewBssid, ssid, now) is not null && _directory.IsDirty)
        {
            DirectoryChanged?.Invoke(this, EventArgs.Empty);
        }

        _history.Associated(change);

        if (!change.IsApChange)
        {
            ApChanged?.Invoke(this, change);
            return;
        }

        ApChangesText = _tracker.ApChanges.ToString(CultureInfo.InvariantCulture);
        LastChangeText = Format.LocalTime(change.AtUtc);
        var from = NameOf(change.PreviousBssid);
        var to = NameOf(change.NewBssid);
        Notification = change.Kind == AccessPointChangeKind.Roamed
            ? $"AP change: {from} → {to}"
            : $"Reconnected to another AP: {from} → {to}";
        NotificationTime = string.Create(CultureInfo.InvariantCulture,
            $"{Format.LocalTime(change.AtUtc)} · AP change #{_tracker.ApChanges}");
        _notificationUntil = now + NotificationDuration;
        ApChanged?.Invoke(this, change);
    }

    /// <summary>Alias or automatic name of a BSSID, for messages.</summary>
    public string NameOf(string? bssid) => _directory.Find(bssid)?.DisplayName ?? bssid ?? "unknown access point";

    private void ShowIdentity()
    {
        if (_record is null)
        {
            DisplayName = "Unknown access point";
            AutomaticName = string.Empty;
            HasAlias = false;
            Manufacturer = Format.None;
            ManufacturerNote = null;
            Bssid = Format.None;
            ShowManufacturer = false;
            return;
        }

        DisplayName = _record.DisplayName;
        AutomaticName = _record.AutomaticName;
        HasAlias = _record.Alias is not null;
        Bssid = _record.BssidDisplay;
        Manufacturer = _record.Vendor;
        ShowManufacturer = !_record.DisplayName.Contains(_record.Vendor, StringComparison.OrdinalIgnoreCase);
        var locallyAdministered = MacAddress.TryParse(_record.Bssid, out var mac) && mac.IsLocallyAdministered;
        ManufacturerNote = _record.Organization is { } org
            ? $"Registered to {org} (IEEE). Best effort: the manufacturer of the radio, not the access point model."
            : locallyAdministered
                ? "Locally administered address: the manufacturer cannot be derived from it."
                : _record.VendorPending
                    ? "Manufacturer database not installed (tools\\Update-MacVendors.ps1)."
                    : "Prefix not found in the manufacturer database.";
    }

    /// <summary>Updates the history rows in place (only when the history or a name changed).</summary>
    private void RefreshHistory(bool force)
    {
        if (!force && _history.Version == _historyVersion)
        {
            return;
        }

        _historyVersion = _history.Version;
        var visits = _history.Visits.OrderBy(v => v.FirstSeenUtc).ToList();
        var keep = new HashSet<string>(visits.Select(v => v.Bssid), StringComparer.Ordinal);
        for (var i = HistoryRows.Count - 1; i >= 0; i--)
        {
            if (!keep.Contains(HistoryRows[i].Bssid))
            {
                HistoryRows.RemoveAt(i);
            }
        }

        foreach (var visit in visits)
        {
            var row = HistoryRows.FirstOrDefault(r => r.Bssid == visit.Bssid);
            if (row is null)
            {
                var display = MacAddress.TryParse(visit.Bssid, out var mac) ? mac.ToDisplayString() : visit.Bssid;
                row = new AccessPointHistoryRow(visit.Bssid, display);
                HistoryRows.Add(row);
            }

            var record = _directory.Find(visit.Bssid);
            row.Name = record?.DisplayName ?? visit.Bssid;
            row.Vendor = record?.Vendor ?? VendorNames.Unknown;
            row.Ssid = visit.LastSsid ?? Format.None;
            row.Band = visit.LastBand is { } lb ? BandKindOf(lb) : WifiBandKind.None;
            var band = visit.LastBand is { } b ? WifiFacts.BandName(b) : null;
            var channel = visit.LastChannel is { } c ? string.Create(CultureInfo.InvariantCulture, $"ch {c}") : null;
            row.BandChannel = band is null && channel is null ? Format.None : string.Join(" · ", new[] { band, channel }.Where(x => x is not null));
            row.FirstSeen = Format.LocalTime(visit.FirstSeenUtc);
            row.LastSeen = Format.LocalTime(visit.LastSeenUtc);
            row.Associations = visit.Associations;
            row.Strongest = visit.StrongestMeasuredRssi is { } strong
                ? Dbm(strong)
                : visit.StrongestEstimatedRssi is { } est ? Dbm(est) + " est." : Format.None;
            row.Mean = visit.MeanMeasuredRssi is { } mean
                ? string.Create(CultureInfo.InvariantCulture, $"{mean:0.0} dBm")
                : visit.MeanEstimatedRssi is { } meanEst ? string.Create(CultureInfo.InvariantCulture, $"{meanEst:0.0} dBm est.") : Format.None;
            row.Reads = string.Create(CultureInfo.InvariantCulture,
                $"{visit.Reads} ({visit.MeasuredRssiReads} measured, {visit.EstimatedRssiReads} estimated, {visit.MissingRssiReads} missing)");
            row.IsCurrent = visit.Bssid == _tracker.CurrentBssid;
        }
    }

    private static string Dbm(int value) => string.Create(CultureInfo.InvariantCulture, $"{value} dBm");

    private void ShowNothing(string status)
    {
        IsConnected = false;
        StatusText = status;
        Quality = null;
        QualityText = Format.None;
        Level = SignalLevel.None;
        RssiText = Format.None;
        RssiDbm = null;
        RssiBadge = null;
        RssiNote = null;
        BandChannel = Format.None;
        Band = WifiBandKind.None;
        Ssid = Format.None;
        _record = null;
        ShowIdentity();
        DisplayName = "No access point";
        RefreshCommands();
    }

    private void BeginRename()
    {
        AliasDraft = _record?.Alias ?? _record?.AutomaticName ?? string.Empty;
        IsEditing = true;
    }

    private void SaveAlias()
    {
        var draft = AliasDraft;
        IsEditing = false;
        ApplyAlias(string.Equals(draft?.Trim(), _record?.AutomaticName, StringComparison.Ordinal) ? null : draft);
    }

    private void ApplyAlias(string? alias)
    {
        if (_record is null || !_directory.SetAlias(_record.Bssid, alias))
        {
            return;
        }

        _record = _directory.Find(_record.Bssid);
        ShowIdentity();
        RefreshCommands();
        DirectoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ClearNotification()
    {
        NotificationTime = null;
        Notification = null;
        _notificationUntil = null;
    }

    private void RefreshCommands()
    {
        BeginRenameCommand.RaiseCanExecuteChanged();
        SaveAliasCommand.RaiseCanExecuteChanged();
        CancelRenameCommand.RaiseCanExecuteChanged();
        ClearAliasCommand.RaiseCanExecuteChanged();
    }
}
