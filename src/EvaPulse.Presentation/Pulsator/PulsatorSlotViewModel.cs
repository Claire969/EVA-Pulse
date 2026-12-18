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

    /// <summary>No target: automatic target unknown (no gateway), nothing discovered, name not resolved…</summary>
    Unavailable,

    /// <summary>6.5-m2: resolving a host name or discovering the upstream hop (nothing measured yet, never a loss).</summary>
    Discovering,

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
    private PulsatorTarget? _target;
    private readonly PulsatorAlertTracker _alerts = new();

    // m2 alert editor fields
    private bool _editAlerts;
    private bool _editSound;
    private bool _editFlash;
    private bool _editShake;
    private bool _editRecovery;
    private bool? _lastMeasuredOk; // m3: failure / recovery events (measured attempts only)
    private string _editLatency = string.Empty;
    private string _editFailures = string.Empty;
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
        AcknowledgeCommand = new RelayCommand(Acknowledge, () => _alerts.Level != PulsatorAlertLevel.None || _alerts.Recovered);
    }

    public PulsatorSlotKind Kind => _config.Kind;

    public PulsatorSlotConfig Config => _config;

    public ChartSeries Series { get; } = new();

    public string Label => _config.Label;

    /// <summary>"ICMP ping" or "DNS check (query name)" — a DNS check is a real query, not a ping to a DNS server.</summary>
    public string Method => _config.Protocol == ProbeProtocol.Dns ? $"DNS check · query {_config.DnsQueryName}" : "ICMP ping";

    public string TargetText => _effectiveTarget is { } target
        ? target + (_target?.Note is { Length: > 0 } note && note != "manual" ? $" ({note})" : string.Empty)
        : _target?.Note ?? "—";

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

    /// <summary>
    /// 6.5-m2: the current RTT — the latest sample when it is recent (≤ 3 cadences, at least 5 s) and the probe runs;
    /// "lost" when the latest measured attempt failed; "—" otherwise (never a stale value shown as current).
    /// </summary>
    public string CurrentText
    {
        get
        {
            if (_state != PulsatorSlotState.Running || _stats?.Latest is not { } latest)
            {
                return "—";
            }

            var limit = TimeSpan.FromTicks(Math.Max(_config.Interval.Ticks * 3, TimeSpan.FromSeconds(5).Ticks));
            if (_owner.Services.Pulse.Clock.Elapsed - latest.SentAt > limit + _config.Timeout)
            {
                return "—";
            }

            return latest.Outcome.IsSuccess() && latest.RoundTripTime is { } rtt
                ? string.Create(CultureInfo.InvariantCulture, $"{rtt.TotalMilliseconds:0} ms")
                : latest.Outcome == ProbeOutcome.LocalError ? "—" : "lost";
        }
    }

    /// <summary>6.5-m2: received / sent network attempts over the last 60 s and since Play (local errors apart).</summary>
    public string CountsText
    {
        get
        {
            static string Of(Core.Statistics.ProbeStatistics? p) => p is null || p.NetworkAttempts == 0
                ? "0 / 0"
                : string.Create(CultureInfo.InvariantCulture, $"{p.NetworkAttempts - (p.Failed - p.LocalErrors)} / {p.NetworkAttempts}");
            return $"received / sent: {Of(_stats?.Rolling)} (60 s) · {Of(_stats?.Session)} (since Play)";
        }
    }

    /// <summary>6.5-m2: health for the lights (m3): inactive, healthy, degraded (alert / threshold), failed (latest measured attempt).</summary>
    public PulsatorHealth Health
    {
        get
        {
            if (_state != PulsatorSlotState.Running || _stats?.Latest is not { } latest || CurrentText == "—")
            {
                return PulsatorHealth.Inactive;
            }

            // m3: measured health, independent of the opt-in alert / notification policy (no invented threshold):
            // failed = the latest measured attempt failed; degraded = it answered, but measured attempts failed in the last
            // 60 s, or it is above the user's own latency threshold; healthy otherwise.
            if (!latest.Outcome.IsSuccess())
            {
                return PulsatorHealth.Failed;
            }

            var recentFailures = _stats!.Rolling.Failed - _stats.Rolling.LocalErrors > 0;
            return recentFailures || (_config.Alerts.LatencyThresholdMs is { } limit && latest.RoundTripTime?.TotalMilliseconds >= limit)
                ? PulsatorHealth.Degraded
                : PulsatorHealth.Healthy;
        }
    }

    private bool _isDetailsOpen;
    private bool _isPlotted = true;
    private int _failRun;

    /// <summary>
    /// m3.1: this probe's curve is drawn on the Advanced timeline (presentation filter only — the probe keeps
    /// monitoring, its samples, statistics, health, alerts and events are unchanged).
    /// </summary>
    public bool IsPlotted
    {
        get => _isPlotted;
        set
        {
            if (SetProperty(ref _isPlotted, value))
            {
                _owner.RaisePlotted();
            }
        }
    }

    /// <summary>m3 (Advanced): the row's details & settings disclosure is open (presentation only).</summary>
    public bool IsDetailsOpen { get => _isDetailsOpen; set => SetProperty(ref _isDetailsOpen, value); }

    /// <summary>
    /// m3.2: what the light shows. An observed interface outage while monitoring turns it red (Failed colour) — the
    /// probe's own <see cref="Health"/>, samples and statistics stay "unavailable", never a measured failure.
    /// </summary>
    public PulsatorHealth LightHealth => _owner.HasOutage ? PulsatorHealth.Failed : Health;

    /// <summary>m3.2: the light's text (outage first, then the measured health).</summary>
    public string LightText => _owner.CurrentOutage is { } o ? $"{Label}: {o.Title} — probe unavailable, no measurement" : HealthText;

    internal void RaiseLight()
    {
        OnPropertyChanged(nameof(LightHealth));
        OnPropertyChanged(nameof(LightText));
    }

    /// <summary>m3: the light's accessible text (the colour is never the only signal).</summary>
    public string HealthText => Health switch
    {
        PulsatorHealth.Healthy => $"{Label}: answering",
        PulsatorHealth.Degraded => $"{Label}: answering, with recent failures or above its threshold",
        PulsatorHealth.Failed => $"{Label}: latest attempt failed",
        _ => $"{Label}: {StateText}",
    };

    /// <summary>m3 compact row: the target without its explanation (the details overlay has it).</summary>
    public string ShortTarget => _effectiveTarget ?? (_state == PulsatorSlotState.Discovering ? "discovering…" : "—");

    /// <summary>m3 compact row: measured loss of the last 60 s in %, "—" before any measured attempt.</summary>
    public string LossPercent => _stats?.Rolling is { NetworkAttempts: > 0 } r
        ? string.Create(CultureInfo.InvariantCulture, $"{(r.Failed - r.LocalErrors) * 100.0 / r.NetworkAttempts:0.0} %")
        : "—";

    public string MinAvgMax => _stats?.Rolling.Latency is { } l
        ? string.Create(CultureInfo.InvariantCulture, $"{l.MinimumMs:0.0} / {l.AverageMs:0.0} / {l.MaximumMs:0.0} ms")
        : "—";

    /// <summary>
    /// Jitter: mean |RTT(n) − RTT(n−1)| over consecutive answered samples of the last 60 s, in ms; shown from
    /// <see cref="MinimumJitterPairs"/> pairs (3 answers) — fewer is "—", never a fabricated 0.
    /// </summary>
    public string Jitter => _stats?.Rolling.Latency is { JitterMs: { } j, JitterPairCount: >= MinimumJitterPairs }
        ? string.Create(CultureInfo.InvariantCulture, $"{j:0.0} ms")
        : "—";

    public const int MinimumJitterPairs = 2;

    // ----- m2 alerts ------------------------------------------------------------------------------------------------

    public PulsatorAlertLevel AlertLevel => _alerts.Level;

    public bool AlertAcknowledged => _alerts.Acknowledged;

    public bool AlertRecovered => _alerts.Recovered;

    public bool HasAlert => _alerts.Level != PulsatorAlertLevel.None || _alerts.Recovered;

    public string AlertText => _alerts.Text(_config.Alerts);

    public RelayCommand AcknowledgeCommand { get; }

    private void Acknowledge()
    {
        _alerts.Acknowledge();
        Raise();
    }

    /// <summary>Alert tracker (tests).</summary>
    internal PulsatorAlertTracker Alerts => _alerts;

    public bool EditAlerts { get => _editAlerts; set => SetProperty(ref _editAlerts, value); }

    /// <summary>m3 notifications (opt-in, only with alerts on): system sound, taskbar flash, lights shake, recovery too.</summary>
    public bool EditSound { get => _editSound; set => SetProperty(ref _editSound, value); }

    public bool EditFlash { get => _editFlash; set => SetProperty(ref _editFlash, value); }

    public bool EditShake { get => _editShake; set => SetProperty(ref _editShake, value); }

    public bool EditRecovery { get => _editRecovery; set => SetProperty(ref _editRecovery, value); }

    /// <summary>Latency threshold in ms; empty = latency not alerted.</summary>
    public string EditLatency { get => _editLatency; set => SetProperty(ref _editLatency, value ?? string.Empty); }

    /// <summary>Consecutive measured failures that raise the alarm (default 3).</summary>
    public string EditFailures { get => _editFailures; set => SetProperty(ref _editFailures, value ?? string.Empty); }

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
        EditAlerts = _config.Alerts.Enabled;
        EditLatency = _config.Alerts.LatencyThresholdMs?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        EditFailures = _config.Alerts.ConsecutiveFailures.ToString(CultureInfo.InvariantCulture);
        EditSound = _config.Alerts.Sound;
        EditFlash = _config.Alerts.Flash;
        EditShake = _config.Alerts.Shake;
        EditRecovery = _config.Alerts.NotifyRecovery;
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

        int? latency = null;
        if (!string.IsNullOrWhiteSpace(EditLatency))
        {
            if (!int.TryParse(EditLatency, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms))
            {
                EditError = "The latency threshold is a whole number of milliseconds (or empty).";
                return false;
            }

            latency = ms;
        }

        if (!int.TryParse(string.IsNullOrWhiteSpace(EditFailures) ? "3" : EditFailures, NumberStyles.Integer, CultureInfo.InvariantCulture, out var failures))
        {
            EditError = "The failure count is a whole number.";
            return false;
        }

        var next = _config with
        {
            Alerts = _config.Alerts with
            {
                Enabled = EditAlerts, LatencyThresholdMs = latency, ConsecutiveFailures = failures,
                Sound = EditSound, Flash = EditFlash, Shake = EditShake, NotifyRecovery = EditRecovery,
            },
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

    /// <summary>
    /// Keeps the lease in step with the Pulsator: running + address + known target → subscribed (updated when anything
    /// changes; a different measurement is a new series); otherwise released (nothing sent, no fabricated loss). m2: the
    /// target comes from <see cref="PulsatorTargets"/> (route gateway, resolved name, discovered hop).
    /// </summary>
    internal void Sync(bool running, bool paused, string adapterId, string adapterName, IPAddress? source, PulsatorTarget resolved)
    {
        _target = resolved;
        _effectiveTarget = resolved.Address;
        var target = running ? resolved.Address : null;
        var transport = _config.Protocol == ProbeProtocol.Dns ? _owner.Services.Dns : _owner.Services.Icmp;
        if (!running)
        {
            Release();
            SetState(PulsatorSlotState.Stopped, "Stopped");
        }
        else if (target is null)
        {
            Release();
            if (resolved.Status is PulsatorTargetStatus.Resolving or PulsatorTargetStatus.Discovering)
            {
                SetState(PulsatorSlotState.Discovering, char.ToUpperInvariant(resolved.Note[0]) + resolved.Note[1..]);
            }
            else
            {
                SetState(PulsatorSlotState.Unavailable, "Unavailable — " + resolved.Note);
            }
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

    /// <summary>m4: target recorded with each measurement (the effective one, e.g. the discovered upstream hop).</summary>
    internal string RecordedTarget => _effectiveTarget ?? _config.Target ?? "—";

    internal string ProtocolName => _config.Protocol == ProbeProtocol.Dns ? "DNS" : "ICMP";

    /// <summary>
    /// m4 pre-roll: samples of the current measurement context still retained in memory since <paramref name="since"/>
    /// (genuine history only; earlier contexts and anything evicted are not available and are not invented).
    /// </summary>
    internal (Guid? Context, IReadOnlyList<Core.Statistics.FinalizedSample> Samples) RetainedSamples(TimeSpan since)
    {
        if (_consumer.View is not { } view || Series.ContextId is not { } context)
        {
            return (null, []);
        }

        var batch = view.GetSamplesAfter(context, 0);
        return batch.ContextId == context ? (context, batch.Samples.Where(s => s.SentAt >= since).ToArray()) : (null, []);
    }

    private void Read(bool paused)
    {
        var read = _consumer.Read();
        if (read.Samples.Count > 0 || read.ContextId != Series.ContextId)
        {
            Series.Append(read.ContextId, read.Samples); // a new measurement or context starts a new chart segment
        }

        _owner.Recorder.Samples(this, read.ContextId, read.Samples); // m4: only while a recording session is open

        // m2 alerts: a new measurement / context restarts counting; only measured samples of a running probe count
        if (read.NewMeasurement || read.NewContext || paused)
        {
            _alerts.Reset();
            _lastMeasuredOk = null; // a new series: no failure / recovery across it
            _failRun = 0;
        }

        if (!paused)
        {
            foreach (var sample in read.Samples)
            {
                // m3 events: first measured failure after an answer (red), first answer after a failure (green)
                if (sample.Outcome is not (ProbeOutcome.Cancelled or ProbeOutcome.LocalError))
                {
                    var ok = sample.Outcome.IsSuccess();
                    var protocol = _config.Protocol == ProbeProtocol.Dns ? "DNS" : "ICMP";
                    var evidence = _config.Protocol == ProbeProtocol.Dns ? "measured DNS query" : "measured ICMP echo";
                    if (_lastMeasuredOk is { } previous && previous != ok)
                    {
                        _owner.RecordEvent(ok
                            ? new ChartEvent(sample.SentAt, ChartEventKind.Recovery, $"{Label}: answering again", Label,
                                string.Create(CultureInfo.InvariantCulture, $"after {_failRun} failed attempt{(_failRun == 1 ? string.Empty : "s")}"), evidence, _owner.AdapterName, protocol, _failRun)
                            : new ChartEvent(sample.SentAt, ChartEventKind.Failure,
                                _config.Protocol == ProbeProtocol.Dns ? $"{Label}: DNS query failed" : $"{Label}: no answer", Label,
                                $"{_effectiveTarget} · {sample.Outcome}", evidence, _owner.AdapterName, protocol));
                    }

                    _failRun = ok ? 0 : _failRun + 1;
                    _lastMeasuredOk = ok;
                }

                if (_alerts.Observe(sample, _config.Alerts) is { } transition)
                {
                    _owner.RaiseAlert(this, transition);
                }
            }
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
        // m3.1: a running probe that can no longer run (no target, route elsewhere) is an event — not a loss
        if (_state == PulsatorSlotState.Running && state is PulsatorSlotState.RouteRefused or PulsatorSlotState.Unavailable)
        {
            _owner.RecordEvent(new ChartEvent(_owner.Services.Pulse.Clock.Elapsed, ChartEventKind.ProbeUnavailable, $"{Label}: cannot run", Label, text, "probe state"));
        }

        _state = state;
        _stateText = text;
        if (state is not (PulsatorSlotState.Running or PulsatorSlotState.Waiting))
        {
            _alerts.Reset(); // stopped / paused / unavailable / discovering / route refused: no alert, no recovery claim
        }
    }

    /// <summary>Releases the lease (Stop, interface lost, close). The chart keeps what it has; the next Play starts a new segment.</summary>
    internal void Release()
    {
        if (_consumer.Release())
        {
            _stats = null;
        }
    }

    private void Raise()
    {
        OnPropertyChanged(string.Empty);
        AcknowledgeCommand?.RaiseCanExecuteChanged();
    }
}

/// <summary>6.5-m2: health of one probe for the lights (text and tooltip always say it too; colour never alone).</summary>
public enum PulsatorHealth
{
    /// <summary>Stopped, paused, unavailable, discovering, waiting, or no recent sample (grey).</summary>
    Inactive,

    Healthy,

    /// <summary>Answers at or above the latency threshold, or a degradation alarm.</summary>
    Degraded,

    /// <summary>The latest measured attempt failed, or a failure alarm.</summary>
    Failed,
}
