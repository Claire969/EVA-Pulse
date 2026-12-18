using System.Globalization;
using EvaPulse.Core.Models;
using EvaPulse.Core.Recording;
using EvaPulse.Core.Statistics;
using EvaPulse.Presentation.Chart;

namespace EvaPulse.Presentation.Pulsator;

/// <summary>
/// 6.5-m4 — the Pulsator's explicit recording (Black Box). One per Pulsator instance (shared by Simple / Advanced,
/// docked / detached: it lives in the view model, not in a view).
/// <list type="bullet">
/// <item>Nothing is recorded unless the user presses Record; nothing resumes after a restart (not saved in the layout).</item>
/// <item>Record never starts monitoring and never sends anything: it writes what the Pulsator already observes. With
/// monitoring stopped or paused the session stays open and holds no measurement for that time (the pause / stop
/// boundaries are recorded as events).</item>
/// <item>Measurements are the real finalized samples (context + sequence identity, real round-trip only on an answer);
/// events and outage spans are written as observed, with their evidence. Nothing is synthesized or backfilled.</item>
/// <item>Optional pre-roll (explicit, default off): only samples and events still retained in memory, at most
/// <see cref="PreRollSpan"/>, marked as pre-roll.</item>
/// <item>All writes are queued to the shared <see cref="IRecordingStore"/>: no disk access on the UI thread.</item>
/// </list>
/// </summary>
public sealed class PulsatorRecorder
{
    public static readonly TimeSpan PreRollSpan = TimeSpan.FromSeconds(60);

    private readonly PulsatorViewModel _owner;
    // m4.1: one logical outage = one identity for the whole session. Keyed by the span's monotonic start (stable in the
    // OutageLog for the span's life, whatever its kind becomes); the UTC start is computed ONCE and reused for every upsert.
    private readonly Dictionary<TimeSpan, WrittenOutage> _outagesWritten = [];
    private long _outageVersion = -1;
    private TimeSpan _startedAt;
    private DateTimeOffset _anchorUtc;

    private sealed record WrittenOutage(DateTimeOffset StartUtc, OutageEnd End, OutageKind Kind);

    internal PulsatorRecorder(PulsatorViewModel owner) => _owner = owner;

    public bool IsRecording => SessionId is not null;

    public Guid? SessionId { get; private set; }

    public string? Name { get; private set; }

    public DateTimeOffset? StartUtc { get; private set; }

    public bool PreRoll { get; private set; }

    /// <summary>Items handed to the store in this session (measurements, events, outage updates).</summary>
    public long Written { get; private set; }

    /// <summary>Items the store refused (bounded queue full): recorded as a gap by the writer.</summary>
    public long Refused { get; private set; }

    /// <summary>Last problem (start refused, storage failure), or null.</summary>
    public string? Error { get; private set; }

    public TimeSpan Elapsed => IsRecording ? _owner.Services.Pulse.Clock.Elapsed - _startedAt : TimeSpan.Zero;

    private IRecordingStore? Store => _owner.Services.Recording;

    /// <summary>
    /// m4.1: UTC of a monotonic time on the session's fixed time base — the wall clock read ONCE at Record, plus monotonic
    /// offsets. The same monotonic instant always maps to the same UTC within a session (m4 re-read the wall clock for
    /// every item: a sub-millisecond drift between two reads gave one outage several start times — and several rows).
    /// A wall-clock change during a session does not move its timestamps; order and durations stay exact.
    /// </summary>
    internal DateTimeOffset Utc(TimeSpan monotonic) => _anchorUtc + (monotonic - _startedAt);

    /// <summary>Starts a session. False (with <see cref="Error"/>) when no store is available or it refuses.</summary>
    public bool Start(string name, bool preRoll)
    {
        if (IsRecording)
        {
            return true;
        }

        if (Store is not { } store)
        {
            Error = "Recording is not available in this build.";
            return false;
        }

        var id = Guid.NewGuid();
        var now = _owner.Services.Pulse.Clock.Elapsed;
        var start = _owner.Services.Pulse.Time.GetUtcNow(); // the session's time base (read once)
        var session = new RecordingSessionInfo
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(name) ? _owner.DefaultRecordingName() : name.Trim(),
            ModuleKind = "pulsator",
            ModuleInstanceId = _owner.InstanceId,
            StartUtc = start,
            InterfaceId = _owner.AdapterId,
            InterfaceName = _owner.AdapterName,
            Context = _owner.RecordingContext(),
            PreRoll = preRoll ? PreRollSpan : TimeSpan.Zero,
        };
        if (!store.Begin(session))
        {
            Error = $"Recording could not start: {store.Status.Message}";
            return false;
        }

        SessionId = id;
        Name = session.Name;
        StartUtc = start;
        PreRoll = preRoll;
        Written = 0;
        Refused = 0;
        Error = null;
        _startedAt = now;
        _anchorUtc = start;
        _outagesWritten.Clear();
        _outageVersion = -1;
        Put(new RecordedEvent(id, start, "Recording", "Recording started", Detail: Monitoring(),
            Evidence: preRoll ? "user action · pre-roll of up to 60 s from memory requested" : "user action"));
        if (preRoll)
        {
            WritePreRoll(now);
        }

        Outages(_owner.Outages);
        return true;
    }

    /// <summary>Finalizes the session (queued; the store writes it in order after everything already queued).</summary>
    public void Stop(string reason = "stopped by the user")
    {
        if (SessionId is not { } id || Store is not { } store)
        {
            return;
        }

        var now = _owner.Services.Pulse.Clock.Elapsed;
        Outages(_owner.Outages);
        // m4.1: an outage still ongoing when the recording stops ends *for this recording* — observation ended at the stop,
        // never a recovery (the network may still be down; the live span itself stays open in the Pulsator).
        foreach (var span in _owner.Outages.All().Where(o => o.IsOpen && _outagesWritten.ContainsKey(o.Start)))
        {
            WriteOutage(id, span with { End = now, EndKind = OutageEnd.ObservationEnded, EndReason = "recording stopped while the interface was still down" });
        }

        Put(new RecordedEvent(id, Utc(now), "Recording", "Recording stopped", Detail: reason, Evidence: "user action"));
        store.End(id, Utc(now), reason);
        SessionId = null;
        Name = null;
        StartUtc = null;
    }

    /// <summary>Called on every Pulsator tick while recording: storage health, outage changes.</summary>
    internal void Tick()
    {
        if (SessionId is null || Store is not { } store)
        {
            return;
        }

        if (store.Status.Health == RecordingStoreHealth.Failed)
        {
            Error = store.Status.Message; // recording disabled by the storage; monitoring continues
            SessionId = null;
            Name = null;
            StartUtc = null;
            return;
        }

        Outages(_owner.Outages);
    }

    internal void Samples(PulsatorSlotViewModel slot, Guid? contextId, IReadOnlyList<FinalizedSample> samples, bool preRoll = false)
    {
        if (SessionId is not { } id || contextId is not { } context)
        {
            return;
        }

        foreach (var sample in samples)
        {
            if (sample.Outcome == ProbeOutcome.Cancelled)
            {
                continue; // a cancelled attempt is not a measurement
            }

            if (!preRoll && sample.SentAt < _startedAt)
            {
                continue; // m4.1 boundary: a session holds attempts SENT from Record on (one in flight at Record is not backfilled)
            }

            Put(new RecordedMeasurement(id, slot.ConsumerId, slot.Label, context, sample.SequenceNumber, Utc(sample.SentAt),
                slot.RecordedTarget, slot.ProtocolName, sample.Outcome.ToString(),
                sample.RoundTripTime is { } rtt && sample.Outcome.IsSuccess() ? rtt.TotalMilliseconds : null, preRoll));
        }
    }

    internal void Event(ChartEvent item, bool preRoll = false)
    {
        if (SessionId is not { } id || (!preRoll && item.Time < _startedAt))
        {
            return; // m4.1 boundary: events observed before Record only through the explicit pre-roll
        }

        Put(new RecordedEvent(id, Utc(item.Time), item.Kind.ToString(), item.Text, item.Probe, item.Detail, item.Evidence, item.Interface,
            item.Protocol, item.Count, preRoll));
    }

    private void Outages(OutageLog log)
    {
        if (SessionId is not { } id || log.Version == _outageVersion)
        {
            return;
        }

        _outageVersion = log.Version;
        foreach (var span in log.All())
        {
            // spans open at Record, or starting / changing during the session (a span closed before Record is not part of it)
            if (span.End is { } end && end < _startedAt && !_outagesWritten.ContainsKey(span.Start))
            {
                continue;
            }

            if (_outagesWritten.TryGetValue(span.Start, out var seen) && seen.End == span.EndKind && seen.Kind == span.Kind)
            {
                continue;
            }

            WriteOutage(id, span);
        }
    }

    /// <summary>One logical outage → one stable UTC start (its storage identity), reused by every later update.</summary>
    private void WriteOutage(Guid id, OutageSpan span)
    {
        var startUtc = _outagesWritten.TryGetValue(span.Start, out var seen) ? seen.StartUtc : Utc(span.Start);
        _outagesWritten[span.Start] = new WrittenOutage(startUtc, span.EndKind, span.Kind);
        Put(new RecordedOutage(id, startUtc, span.End is { } e ? Utc(e) : null, span.Kind.ToString(), span.EndKind.ToString(),
            span.EndReason, span.StartObserved, span.Interface, span.Evidence));
    }

    private void WritePreRoll(TimeSpan now)
    {
        var since = now - PreRollSpan;
        foreach (var slot in _owner.Slots)
        {
            var (context, samples) = slot.RetainedSamples(since);
            Samples(slot, context, samples, preRoll: true);
        }

        foreach (var item in _owner.Events.Between(since, now))
        {
            Event(item, preRoll: true);
        }
    }

    private string Monitoring() => _owner.RunState switch
    {
        PulsatorRunState.Running => "monitoring running",
        PulsatorRunState.Paused => "monitoring paused: nothing is measured until Resume",
        _ => "monitoring stopped: nothing is measured until Play (Record never starts monitoring)",
    };

    private void Put(RecordingItem item)
    {
        if (Store is not { } store)
        {
            return;
        }

        if (item is RecordedMeasurement or RecordedEvent or RecordedOutage)
        {
            if (store.Enqueue(item))
            {
                Written++;
            }
            else
            {
                Refused++;
            }
        }
    }

    /// <summary>Short state for the UI: "● REC 02:14".</summary>
    public string StateText
    {
        get
        {
            if (!IsRecording)
            {
                return Error is null ? "Not recording" : $"Not recording — {Error}";
            }

            var e = Elapsed;
            var clock = e.TotalHours >= 1
                ? string.Create(CultureInfo.InvariantCulture, $"{(int)e.TotalHours}:{e.Minutes:00}:{e.Seconds:00}")
                : string.Create(CultureInfo.InvariantCulture, $"{e.Minutes:00}:{e.Seconds:00}");
            var monitoring = _owner.RunState switch
            {
                PulsatorRunState.Paused => " · monitoring paused: nothing measured",
                PulsatorRunState.Stopped => " · monitoring stopped: nothing measured until Play",
                _ => string.Empty,
            };
            var health = Store?.Status is { Health: RecordingStoreHealth.Degraded } status ? " · " + status.Message : string.Empty;
            return $"● REC {clock}{monitoring}{health}";
        }
    }
}
