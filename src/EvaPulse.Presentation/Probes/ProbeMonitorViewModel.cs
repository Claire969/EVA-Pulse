using System.Collections.ObjectModel;
using EvaPulse.Core.Models;
using EvaPulse.Core.Pulse;

namespace EvaPulse.Presentation.Probes;

/// <summary>
/// Phase 6.4.1 — the read side of Pulse Core for the Probe Launcher and the Probe Manager (one instance, shared by both
/// views and the Dock icon). It only reads immutable snapshots and calls the existing pause / suspend API: it never
/// subscribes, never creates a probe, never sends anything.
/// </summary>
/// <remarks>
/// Refresh is driven by the view's UI timer (bounded, ~8 Hz) and only while a view is attached; the Dock icon reads the
/// cheap summary on the application tick. The constellation glow comes from the engine's real dispatch counter per
/// stream: a refresh in which the counter increased raises one coalesced emission for that row. When the first view
/// attaches the counters are re-baselined, so opening a window never replays past emissions.
/// </remarks>
public sealed class ProbeMonitorViewModel : ObservableObject
{
    /// <summary>Static activity cue window (animations off).</summary>
    public static readonly TimeSpan RecentActivity = TimeSpan.FromSeconds(1.5);

    /// <summary>Rows shown in the compact Probe Launcher before "+N more".</summary>
    public const int CompactRowLimit = 6;

    /// <summary>UI refresh period while a view is attached (bounded: 8 Hz).</summary>
    public static readonly TimeSpan RefreshPeriod = TimeSpan.FromMilliseconds(125);

    private readonly PulseCore _core;
    private readonly Func<string, bool> _confirm;
    private readonly Dictionary<string, long> _seenDispatches = new(StringComparer.Ordinal);
    private long _order;
    private int _attached;
    private bool _rebaseline = true;
    private PulseCoreSnapshot? _last;

    private string _search = string.Empty;
    private string _protocolFilter = AllFilter;
    private string _stateFilter = AllFilter;
    private string _interfaceFilter = AllFilter;
    private ProbeStreamRow? _selected;

    public const string AllFilter = "All";

    public ProbeMonitorViewModel(PulseCore core, Func<string, bool> confirm)
    {
        _core = core ?? throw new ArgumentNullException(nameof(core));
        _confirm = confirm ?? (_ => false);
        TogglePauseAllCommand = new RelayCommand(TogglePauseAll);
        OpenManagerCommand = new RelayCommand(() => ManagerRequested?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>Every actual stream, in first-seen order (one row per shared stream).</summary>
    public ObservableCollection<ProbeStreamRow> Rows { get; } = [];

    /// <summary>Probe Launcher subset (bounded; never an invisible expansion of every row).</summary>
    public ObservableCollection<ProbeStreamRow> CompactRows { get; } = [];

    /// <summary>Probe Manager rows after search and filters (same row objects, same order).</summary>
    public ObservableCollection<ProbeStreamRow> FilteredRows { get; } = [];

    public int MoreCount => Math.Max(0, Rows.Count - CompactRows.Count);

    public string MoreText => MoreCount == 0 ? string.Empty : $"+{MoreCount} more — open Probe Manager";

    // ----- Summary (definitions shown in the tooltips) ------------------------------------------------------------

    /// <summary>Streams currently sending (state Active).</summary>
    public int ActiveStreams { get; private set; }

    /// <summary>Every existing stream (active, waiting, suspended, paused, refused, faulted).</summary>
    public int StreamCount { get; private set; }

    /// <summary>Live subscriptions (leases), whatever their pause state.</summary>
    public int ConsumerCount { get; private set; }

    /// <summary>Streams explicitly suspended.</summary>
    public int SuspendedStreams { get; private set; }

    /// <summary>Streams whose transport stopped returning (engine fault, not a target timeout).</summary>
    public int FaultedStreams { get; private set; }

    public bool IsGloballyPaused { get; private set; }

    public ProbeEngineKind EngineKind { get; private set; } = ProbeEngineKind.Idle;

    public string EngineText => EngineKind switch
    {
        ProbeEngineKind.Idle => "Pulse Core idle — no probe requested (normal)",
        ProbeEngineKind.Paused => "Pulse Core paused — every recurring probe is paused",
        ProbeEngineKind.Fault => "Pulse Core fault — a probe's transport is not returning (engine problem, not a target timeout)",
        _ => "Pulse Core running",
    };

    public string SummaryText => $"{ActiveStreams} active · {StreamCount} streams · {ConsumerCount} consumers"
                                 + (SuspendedStreams > 0 ? $" · {SuspendedStreams} suspended" : string.Empty)
                                 + (FaultedStreams > 0 ? $" · {FaultedStreams} faulted" : string.Empty)
                                 + (IsGloballyPaused ? " · paused" : string.Empty);

    /// <summary>Dock icon tooltip: actual streams, subscribers and pause state.</summary>
    public string ToolTip => "Probe Launcher — Pulse Core\n" + EngineText + "\n" + SummaryText
                             + "\nClick: show / hide the Probe Launcher · Right-click: Pause / Resume all, Probe Manager";

    public string PauseAllLabel => IsGloballyPaused ? "Resume all monitoring" : "Pause all monitoring";

    public RelayCommand TogglePauseAllCommand { get; }

    public RelayCommand OpenManagerCommand { get; }

    /// <summary>The Probe Manager window is asked for (one reusable window: the view brings it forward).</summary>
    public event EventHandler? ManagerRequested;

    // ----- Manager filters / selection ------------------------------------------------------------------------------

    public string SearchText
    {
        get => _search;
        set
        {
            if (SetProperty(ref _search, value ?? string.Empty))
            {
                ApplyFilter();
            }
        }
    }

    public IReadOnlyList<string> ProtocolChoices { get; } = [AllFilter, "ICMP", "DNS"];

    public IReadOnlyList<string> StateChoices { get; } = [AllFilter, "active", "waiting", "suspended", "paused", "route refused", "faulted"];

    public ObservableCollection<string> InterfaceChoices { get; } = [AllFilter];

    public string ProtocolFilter
    {
        get => _protocolFilter;
        set
        {
            if (SetProperty(ref _protocolFilter, value ?? AllFilter))
            {
                ApplyFilter();
            }
        }
    }

    public string StateFilter
    {
        get => _stateFilter;
        set
        {
            if (SetProperty(ref _stateFilter, value ?? AllFilter))
            {
                ApplyFilter();
            }
        }
    }

    public string InterfaceFilter
    {
        get => _interfaceFilter;
        set
        {
            if (SetProperty(ref _interfaceFilter, value ?? AllFilter))
            {
                ApplyFilter();
            }
        }
    }

    /// <summary>Selected stream (kept by identity across updates; cleared only when the stream is released).</summary>
    public ProbeStreamRow? Selected
    {
        get => _selected;
        set => SetProperty(ref _selected, value);
    }

    // ----- Lifecycle ------------------------------------------------------------------------------------------------

    /// <summary>Views attached (Probe Launcher shown, Probe Manager open). The UI timer runs only while this is &gt; 0.</summary>
    public bool IsAttached => _attached > 0;

    /// <summary>A view starts showing rows. The first attach re-baselines emissions (no replay of past dispatches).</summary>
    public void Attach()
    {
        if (_attached++ == 0)
        {
            _rebaseline = true;
            Refresh();
            OnPropertyChanged(nameof(IsAttached));
        }
    }

    /// <summary>A view stops showing rows (hidden, closed). Idempotent per view; never below zero.</summary>
    public void Detach()
    {
        if (_attached == 0)
        {
            return;
        }

        if (--_attached == 0)
        {
            OnPropertyChanged(nameof(IsAttached));
        }
    }

    /// <summary>
    /// Reads one snapshot (no network work) and updates rows, summary and emissions. Called by the UI timer while a view
    /// is attached, and by the application tick for the Dock icon's summary (then <paramref name="rowsToo"/> is false).
    /// </summary>
    public void Refresh(bool rowsToo = true)
    {
        var snapshot = _core.GetSnapshot();
        UpdateSummary(snapshot);
        if (!rowsToo || !IsAttached)
        {
            _last = snapshot;
            return;
        }

        var now = _core.Clock.Elapsed;
        var rebaseline = _rebaseline;
        _rebaseline = false;
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var stream in snapshot.Streams)
        {
            present.Add(stream.StreamId);
            var seen = _seenDispatches.TryGetValue(stream.StreamId, out var before);
            var emitted = seen && !rebaseline && stream.Dispatches > before;
            _seenDispatches[stream.StreamId] = stream.Dispatches;
            if (Rows.FirstOrDefault(r => r.StreamId == stream.StreamId) is { } row)
            {
                row.Update(stream, now, emitted);
            }
            else
            {
                row = new ProbeStreamRow(stream, _order++, ToggleSuspend, ToggleConsumer);
                row.Update(stream, now, emitted: false); // a new row never glows for dispatches before it was seen
                Rows.Add(row);
            }
        }

        for (var i = Rows.Count - 1; i >= 0; i--)
        {
            if (!present.Contains(Rows[i].StreamId))
            {
                _seenDispatches.Remove(Rows[i].StreamId);
                if (ReferenceEquals(Selected, Rows[i]))
                {
                    Selected = null;
                }

                Rows.RemoveAt(i); // released: never displayed as a fictional stopped stream
            }
        }

        SyncInterfaces();
        SyncCompact();
        ApplyFilter();
        _last = snapshot;
    }

    private void UpdateSummary(PulseCoreSnapshot snapshot)
    {
        var active = snapshot.Streams.Count(s => s.State == PulseStreamState.Active);
        var suspended = snapshot.Streams.Count(s => s.IsSuspended);
        var faulted = snapshot.Streams.Count(s => s.State == PulseStreamState.Faulted);
        var kind = snapshot.Health is PulseSchedulerHealth.Faulted || faulted > 0 ? ProbeEngineKind.Fault
            : snapshot.IsPaused ? ProbeEngineKind.Paused
            : snapshot.Streams.Count == 0 || active == 0 ? ProbeEngineKind.Idle
            : ProbeEngineKind.Active;
        if (_last is not null && active == ActiveStreams && snapshot.Streams.Count == StreamCount && snapshot.Consumers == ConsumerCount
            && suspended == SuspendedStreams && faulted == FaultedStreams && snapshot.IsPaused == IsGloballyPaused && kind == EngineKind)
        {
            return;
        }

        ActiveStreams = active;
        StreamCount = snapshot.Streams.Count;
        ConsumerCount = snapshot.Consumers;
        SuspendedStreams = suspended;
        FaultedStreams = faulted;
        IsGloballyPaused = snapshot.IsPaused;
        EngineKind = kind;
        foreach (var name in SummaryProperties)
        {
            OnPropertyChanged(name);
        }
    }

    private static readonly string[] SummaryProperties =
    [
        nameof(ActiveStreams), nameof(StreamCount), nameof(ConsumerCount), nameof(SuspendedStreams), nameof(FaultedStreams),
        nameof(IsGloballyPaused), nameof(EngineKind), nameof(EngineText), nameof(SummaryText), nameof(ToolTip), nameof(PauseAllLabel),
    ];

    /// <summary>r5.2: satellites drawn around Pulse Core in the Simple view (bounded; the rest is counted, not hidden).</summary>
    public const int OrbitLimit = 12;

    /// <summary>r5.2: one satellite per physical shared stream, at most <see cref="OrbitLimit"/>.</summary>
    public ObservableCollection<ProbeStreamRow> OrbitRows { get; } = [];

    /// <summary>r5.2: streams not drawn in the orbit ("+n streams").</summary>
    public int OrbitMoreCount => Math.Max(0, Rows.Count - OrbitRows.Count);

    public string OrbitMoreText => OrbitMoreCount == 0 ? string.Empty : $"+{OrbitMoreCount} more streams (Advanced view lists them all)";

    private void SyncCompact()
    {
        var orbit = Rows.Take(OrbitLimit).ToList();
        if (!OrbitRows.SequenceEqual(orbit))
        {
            OrbitRows.Clear();
            foreach (var row in orbit)
            {
                OrbitRows.Add(row);
            }
        }

        OnPropertyChanged(nameof(OrbitMoreCount));
        OnPropertyChanged(nameof(OrbitMoreText));
        var wanted = Rows.Take(CompactRowLimit).ToList();
        if (!CompactRows.SequenceEqual(wanted))
        {
            CompactRows.Clear();
            foreach (var row in wanted)
            {
                CompactRows.Add(row);
            }
        }

        OnPropertyChanged(nameof(MoreCount));
        OnPropertyChanged(nameof(MoreText));
    }

    private void SyncInterfaces()
    {
        foreach (var name in Rows.Select(r => r.Interface).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!InterfaceChoices.Contains(name))
            {
                InterfaceChoices.Add(name);
            }
        }
    }

    private bool Matches(ProbeStreamRow row)
    {
        if (_protocolFilter != AllFilter && !string.Equals(row.Protocol, _protocolFilter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (_interfaceFilter != AllFilter && !string.Equals(row.Interface, _interfaceFilter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (_stateFilter != AllFilter && !StateMatches(row.State, _stateFilter))
        {
            return false;
        }

        var search = _search.Trim();
        return search.Length == 0
               || row.Target.Contains(search, StringComparison.OrdinalIgnoreCase)
               || row.Interface.Contains(search, StringComparison.OrdinalIgnoreCase)
               || row.Source.Contains(search, StringComparison.OrdinalIgnoreCase)
               || row.Consumers.Any(c => c.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                                         || c.ConsumerId.Contains(search, StringComparison.OrdinalIgnoreCase));
    }

    private static bool StateMatches(PulseStreamState state, string filter) => filter switch
    {
        "active" => state == PulseStreamState.Active,
        "waiting" => state == PulseStreamState.Waiting,
        "suspended" => state == PulseStreamState.Suspended,
        "paused" => state == PulseStreamState.Paused,
        "route refused" => state == PulseStreamState.RouteRefused,
        "faulted" => state == PulseStreamState.Faulted,
        _ => true,
    };

    /// <summary>Re-applies search / filters keeping the rows' first-seen order and the same row objects.</summary>
    private void ApplyFilter()
    {
        var wanted = Rows.Where(Matches).ToList();
        if (FilteredRows.SequenceEqual(wanted))
        {
            return;
        }

        for (var i = FilteredRows.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(FilteredRows[i]))
            {
                FilteredRows.RemoveAt(i);
            }
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            if (i >= FilteredRows.Count || !ReferenceEquals(FilteredRows[i], wanted[i]))
            {
                var existing = FilteredRows.IndexOf(wanted[i]);
                if (existing >= 0)
                {
                    FilteredRows.Move(existing, i);
                }
                else
                {
                    FilteredRows.Insert(i, wanted[i]);
                }
            }
        }
    }

    // ----- Commands (existing runtime API only) --------------------------------------------------------------------

    /// <summary>
    /// Pause all / Resume all. Pausing asks first when something is running (scope stated); resuming never asks and
    /// clears only the global pause (stream suspensions and consumer pauses stay).
    /// </summary>
    public void TogglePauseAll()
    {
        if (_core.IsPaused)
        {
            _core.ResumeAll();
        }
        else
        {
            var snapshot = _core.GetSnapshot();
            var running = snapshot.Streams.Count(s => s.State == PulseStreamState.Active);
            if (running > 0 && !_confirm(
                    $"Pause all recurring monitoring? {running} probe stream(s) and {snapshot.Consumers} consumer(s) stop sending until you resume. "
                    + "Safety checks (address conflict, DHCP) and Access Point readings are not affected; no network setting is changed."))
            {
                return;
            }

            _core.PauseAll();
        }

        Refresh(rowsToo: IsAttached);
    }

    /// <summary>Suspend / resume one shared stream. Suspending a stream with several consumers asks first (scope stated).</summary>
    public void ToggleSuspend(ProbeStreamRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.IsSuspended)
        {
            _core.ResumeStream(row.StreamId);
        }
        else
        {
            if (row.ConsumerCount > 1 && !_confirm(
                    $"Suspend this shared stream ({row.Protocol} {row.Target} via {row.Interface})? It affects {row.ConsumerCount} consumers: "
                    + string.Join(", ", row.Consumers.Select(c => c.Name)) + ". Nothing is sent for it until you resume it."))
            {
                return;
            }

            _core.SuspendStream(row.StreamId);
        }

        Refresh(rowsToo: IsAttached);
    }

    /// <summary>Pause / resume one consumer (it stays subscribed; no confirmation: it only affects that consumer).</summary>
    public void ToggleConsumer(ProbeConsumerRow consumer)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        if (consumer.IsPaused)
        {
            _core.ResumeConsumer(consumer.ConsumerId);
        }
        else
        {
            _core.PauseConsumer(consumer.ConsumerId);
        }

        Refresh(rowsToo: IsAttached);
    }
}
