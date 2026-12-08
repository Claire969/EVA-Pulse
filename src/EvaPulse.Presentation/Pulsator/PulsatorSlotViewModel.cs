using System.Globalization;
using System.Net;
using EvaPulse.Core.Models;
using EvaPulse.Core.Pulse;
using EvaPulse.Presentation.Chart;
using EvaPulse.Presentation.Probes;

namespace EvaPulse.Presentation.Pulsator;

/// <summary>What one Pulsator probe is doing (text says it; colour never alone).</summary>
public enum PulsatorSlotState
{
    Stopped,

    /// <summary>Started, waiting for an address / link / first answer, or the core is paused.</summary>
    Waiting,

    Running,

    /// <summary>This Pulsator is paused (its consumers only; other consumers of shared streams continue).</summary>
    Paused,

    /// <summary>No target: automatic target unknown (no gateway) or upstream discovery not available yet.</summary>
    Unavailable,

    /// <summary>The route leaves through another interface, or no route: nothing sent, nothing counted.</summary>
    RouteRefused,
}

/// <summary>
/// Phase 6.5 — one Pulsator probe (Gateway, Upstream or Internet): its configuration, its Pulse Core lease while the
/// Pulsator runs (interface-constrained: results are for the selected interface or nothing), its statistics and chart
/// series. It never sends anything itself and never falls back to another interface.
/// </summary>
public sealed class PulsatorSlotViewModel : ObservableObject
{
    private readonly PulsatorViewModel _owner;
    private PulsatorSlotConfig _config;
    private readonly PulseProbeConsumer _consumer;
    private PulsatorSlotState _state = PulsatorSlotState.Stopped;
    private string _stateText = "Stopped";
    private string? _effectiveTarget;
    private Core.Statistics.StatisticsSnapshot? _stats;
    private bool _isEditing;

    // Editor fields (strings: validated on Apply).
    private string _editLabel = string.Empty;
    private string _editTarget = string.Empty;
    private bool _editDns;
    private string _editQuery = string.Empty;
    private string _editTimeout = string.Empty;
    private string _editInterval = string.Empty;
    private string? _editError;

    internal PulsatorSlotViewModel(PulsatorViewModel owner, PulsatorSlotConfig config)
    {
        _owner = owner;
        _config = config;
        _consumer = new PulseProbeConsumer(owner.Services.Pulse);
        EditCommand = new RelayCommand(BeginEdit);
        ApplyEditCommand = new RelayCommand(() => ApplyEdit());
        CancelEditCommand = new RelayCommand(() => IsEditing = false);
        RestoreDefaultCommand = new RelayCommand(RestoreDefault);
    }

    public PulsatorSlotKind Kind => _config.Kind;

    public PulsatorSlotConfig Config => _config;

    public ChartSeries Series { get; } = new();

    public string Label => _config.Label;

    /// <summary>"ICMP ping" or "DNS check (query name)" — a DNS check is a real query, not a ping to a DNS server.</summary>
    public string Method => _config.Protocol == ProbeProtocol.Dns ? $"DNS check · query {_config.DnsQueryName}" : "ICMP ping";

    public string TargetText => _effectiveTarget is { } target
        ? target + (_config.IsAutomaticTarget ? " (auto)" : string.Empty)
        : _config.Kind == PulsatorSlotKind.Upstream && _config.IsAutomaticTarget ? "manual target required" : "—";

    public string CadenceText
    {
        get
        {
            var text = $"every {ProbeText.Interval(_config.Interval)} · timeout {ProbeText.Interval(_config.Timeout)}";
            if (_consumer.View?.EffectiveInterval is { } effective && effective < _config.Interval)
            {
                text += $" · shared stream runs every {ProbeText.Interval(effective)} (one sample per own interval)";
            }

            return text;
        }
    }

    public PulsatorSlotState State => _state;

    public string StateText => _stateText;

    public string LastText => _stats?.Latest is { } latest && _state is PulsatorSlotState.Running or PulsatorSlotState.Paused
        ? ProbeText.Result(latest.Outcome, latest.RoundTripTime)
        : "—";

    public string MinAvgMax => _stats?.Rolling.Latency is { } l
        ? string.Create(CultureInfo.InvariantCulture, $"{l.MinimumMs:0.0} / {l.AverageMs:0.0} / {l.MaximumMs:0.0} ms")
        : "—";

    public string Jitter => _stats?.Rolling.Latency?.JitterMs is { } j ? string.Create(CultureInfo.InvariantCulture, $"{j:0.0} ms") : "—";

    /// <summary>Loss with its denominator and period: no answer among network attempts (local errors apart).</summary>
    public string RollingLoss => LossText(_stats?.Rolling, _stats is { } s ? $"last {s.RollingWindow.TotalSeconds:0} s" : "last 60 s");

    public string SessionLoss => LossText(_stats?.Session, "since Play");

    public string PeriodNote => _stats?.RollingWindowTruncated == true ? "window still filling" : string.Empty;

    private static string LossText(Core.Statistics.ProbeStatistics? stats, string period)
    {
        if (stats is null || stats.NetworkAttempts == 0)
        {
            return $"no attempt yet ({period})";
        }

        var lost = stats.Failed - stats.LocalErrors;
        var text = string.Create(CultureInfo.InvariantCulture,
            $"{lost} / {stats.NetworkAttempts} lost ({lost * 100.0 / stats.NetworkAttempts:0.0} %) · {period}");
        return stats.LocalErrors > 0
            ? text + string.Create(CultureInfo.InvariantCulture, $" · {stats.LocalErrors} local errors (not loss)")
            : text;
    }

    public string RouteText => PulseProbeConsumer.RouteText(_consumer.RouteVerdict);

    // ----- Editor ---------------------------------------------------------------------------------------------------

    public bool IsEditing
    {
        get => _isEditing;
        set => SetProperty(ref _isEditing, value);
    }

    public string EditLabel { get => _editLabel; set => SetProperty(ref _editLabel, value ?? string.Empty); }

    /// <summary>IPv4 address; empty = automatic.</summary>
    public string EditTarget { get => _editTarget; set => SetProperty(ref _editTarget, value ?? string.Empty); }

    public bool EditDns
    {
        get => _editDns;
        set
        {
            if (SetProperty(ref _editDns, value))
            {
                EditInterval = ((int)PulsatorSlotConfig.DefaultInterval(Kind, value ? ProbeProtocol.Dns : ProbeProtocol.IcmpEcho).TotalMilliseconds)
                    .ToString(CultureInfo.InvariantCulture);
            }
        }
    }

    public string EditQuery { get => _editQuery; set => SetProperty(ref _editQuery, value ?? string.Empty); }

    public string EditTimeout { get => _editTimeout; set => SetProperty(ref _editTimeout, value ?? string.Empty); }

    public string EditInterval { get => _editInterval; set => SetProperty(ref _editInterval, value ?? string.Empty); }

    public string? EditError { get => _editError; private set => SetProperty(ref _editError, value); }

    public RelayCommand EditCommand { get; }

    public RelayCommand ApplyEditCommand { get; }

    public RelayCommand CancelEditCommand { get; }

    public RelayCommand RestoreDefaultCommand { get; }

    private void BeginEdit()
    {
        EditLabel = _config.Label;
        EditTarget = _config.Target ?? string.Empty;
        _editDns = _config.Protocol == ProbeProtocol.Dns;
        OnPropertyChanged(nameof(EditDns));
        EditQuery = _config.DnsQueryName;
        EditTimeout = ((int)_config.Timeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
        EditInterval = ((int)_config.Interval.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
        EditError = null;
        IsEditing = true;
    }

    /// <summary>Validates and applies the edit (the lease follows at the next tick: a new target is a new series).</summary>
    public bool ApplyEdit()
    {
        if (!int.TryParse(EditTimeout, NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeout)
            || !int.TryParse(EditInterval, NumberStyles.Integer, CultureInfo.InvariantCulture, out var interval))
        {
            EditError = "Timeout and cadence are whole numbers of milliseconds.";
            return false;
        }

        var next = _config with
        {
            Label = EditLabel.Trim(),
            Target = string.IsNullOrWhiteSpace(EditTarget) ? null : EditTarget.Trim(),
            Protocol = EditDns ? ProbeProtocol.Dns : ProbeProtocol.IcmpEcho,
            DnsQueryName = string.IsNullOrWhiteSpace(EditQuery) ? PulsatorSlotConfig.DefaultQueryName : EditQuery.Trim(),
            Timeout = TimeSpan.FromMilliseconds(timeout),
            Interval = TimeSpan.FromMilliseconds(interval),
        };
        if (next.Validate() is { } error)
        {
            EditError = error;
            return false;
        }

        SetConfig(next);
        IsEditing = false;
        return true;
    }

    private void RestoreDefault()
    {
        SetConfig(PulsatorSlotConfig.Default(Kind));
        IsEditing = false;
    }

    internal void SetConfig(PulsatorSlotConfig config)
    {
        if (config == _config)
        {
            return;
        }

        _config = config;
        Raise();
        _owner.OnSlotConfigChanged(this);
    }

    // ----- Lease and readings (driven by the Pulsator's tick) -------------------------------------------------------

    /// <summary>The automatic or manual target for the current interface context; null when unknown.</summary>
    internal string? ResolveTarget(Core.Ipv4.Ipv4Snapshot? snapshot)
    {
        if (_config.Target is { } manual)
        {
            return manual;
        }

        return _config.Kind switch
        {
            PulsatorSlotKind.Gateway => _config.Protocol == ProbeProtocol.Dns
                ? snapshot?.DnsServers.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.ToString()
                : snapshot?.Gateway?.ToString(),
            PulsatorSlotKind.Internet => PulsatorSlotConfig.DefaultInternetTarget,
            _ => null, // upstream route discovery: 6.5-m2
        };
    }

    /// <summary>
    /// Keeps the lease in step with the Pulsator: running + address + target → subscribed (updated when anything
    /// changes; a different measurement is a new series); otherwise released (nothing sent, no fabricated loss).
    /// </summary>
    internal void Sync(bool running, bool paused, string adapterId, string adapterName, IPAddress? source, Core.Ipv4.Ipv4Snapshot? snapshot)
    {
        var target = running ? ResolveTarget(snapshot) : null;
        _effectiveTarget = ResolveTarget(snapshot);
        var transport = _config.Protocol == ProbeProtocol.Dns ? _owner.Services.Dns : _owner.Services.Icmp;
        if (!running)
        {
            Release();
            SetState(PulsatorSlotState.Stopped, "Stopped");
        }
        else if (target is null)
        {
            Release();
            SetState(PulsatorSlotState.Unavailable, _config.Kind == PulsatorSlotKind.Upstream
                ? "Unavailable — upstream route discovery arrives in 6.5-m2; set a manual target to monitor it"
                : "Unavailable — no gateway on this interface (set a manual target)");
        }
        else if (source is null)
        {
            Release();
            SetState(PulsatorSlotState.Waiting, "Waiting for a usable IPv4 address on this interface");
        }
        else if (transport is null)
        {
            Release();
            SetState(PulsatorSlotState.Unavailable, "Unavailable — no transport for this protocol");
        }
        else
        {
            var subscription = new PulseSubscription
            {
                ConsumerId = ConsumerId,
                ConsumerName = $"Pulsator {adapterName} — {_config.Label}",
                Purpose = $"Pulsator: {_config.Kind.ToString().ToLowerInvariant()} probe of {adapterName}",
                Probe = new PulseProbeDefinition
                {
                    Protocol = _config.Protocol,
                    ContextKind = _config.Protocol == ProbeProtocol.Dns ? ProbeKind.Dns
                        : _config.Kind == PulsatorSlotKind.Gateway ? ProbeKind.Gateway : ProbeKind.Internet,
                    AdapterId = adapterId,
                    AdapterName = adapterName,
                    SourceAddress = source,
                    Target = target,
                    Timeout = _config.Timeout,
                    DnsQueryName = _config.Protocol == ProbeProtocol.Dns ? _config.DnsQueryName : null,
                    Transport = transport,
                },
                Interval = _config.Interval,
                Route = PulseRouteRequirement.InterfaceConstrained, // the selected interface or nothing (no fallback)
            };
            if (_consumer.Sync(subscription, paused) is { } refused)
            {
                _stats = null;
                SetState(PulsatorSlotState.Unavailable, "Unavailable — " + refused);
            }
            else
            {
                Read(paused);
            }
        }

        Raise();
    }

    internal string ConsumerId => $"pulsator:{_owner.InstanceId:N}:{_config.Kind.ToString().ToLowerInvariant()}";

    internal PulseLease? Lease => _consumer.Lease;

    private void Read(bool paused)
    {
        var read = _consumer.Read();
        if (read.Samples.Count > 0 || read.ContextId != Series.ContextId)
        {
            Series.Append(read.ContextId, read.Samples); // a new measurement or context starts a new chart segment
        }

        _stats = _consumer.Statistics();
        var state = _consumer.State;
        (PulsatorSlotState kind, string text) next = state switch
        {
            PulseConsumerState.Paused => (PulsatorSlotState.Paused, "Paused (this Pulsator only; nothing counted while paused)"),
            PulseConsumerState.Waiting => (PulsatorSlotState.Waiting, "Waiting — Pulse Core is paused or this stream is suspended"),
            PulseConsumerState.RouteMismatch => (PulsatorSlotState.RouteRefused, "Route mismatch — Windows would use another interface: nothing sent"),
            PulseConsumerState.RouteUnavailable => (PulsatorSlotState.RouteRefused, "No route from this interface: nothing sent"),
            _ when paused => (PulsatorSlotState.Paused, "Paused"),
            _ when _stats?.Latest is null => (PulsatorSlotState.Waiting, "Waiting for the first answer"),
            _ => (PulsatorSlotState.Running, "Running"),
        };
        SetState(next.kind, next.text);
    }

    private void SetState(PulsatorSlotState state, string text)
    {
        _state = state;
        _stateText = text;
    }

    /// <summary>Releases the lease (Stop, interface lost, close). The chart keeps what it has; the next Play starts a new segment.</summary>
    internal void Release()
    {
        if (_consumer.Release())
        {
            _stats = null;
        }
    }

    private void Raise() => OnPropertyChanged(string.Empty);
}
