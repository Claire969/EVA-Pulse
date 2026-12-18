using System.Text.Json.Nodes;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Pulse;
using EvaPulse.Core.Recording;
using EvaPulse.Presentation.Chart;
using EvaPulse.Presentation.Pulsator;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// 6.5-m4 — Pulsator explicit recording: nothing without Record, Record never starts monitoring, real samples only
/// (identity, UTC, RTT only on an answer), events and outage spans as observed, explicit bounded pre-roll, one recorder
/// per instance across modes and hosts, no resumption after restart, bounded finalization. Fake store and clocks;
/// synthetic documentation addresses.
/// </summary>
public sealed class PulsatorRecordingTests : IAsyncLifetime
{
    /// <summary>Captures what the Pulsator hands to the shared store (the SQLite side is covered in EvaPulse.Storage.Tests).</summary>
    private sealed class FakeStore : IRecordingStore
    {
        public List<RecordingSessionInfo> Begun { get; } = [];
        public List<RecordingItem> Items { get; } = [];
        public List<(Guid Session, string Reason)> Ended { get; } = [];
        public RecordingStoreStatus Current { get; set; } = RecordingStoreStatus.Idle(null);
        public bool Refuse { get; set; }

        public RecordingStoreStatus Status => Current;

        public bool Begin(RecordingSessionInfo session)
        {
            if (Current.Health == RecordingStoreHealth.Failed)
            {
                return false;
            }

            Begun.Add(session);
            return true;
        }

        public bool Enqueue(RecordingItem item)
        {
            if (Refuse)
            {
                return false;
            }

            Items.Add(item);
            return true;
        }

        public void End(Guid sessionId, DateTimeOffset endUtc, string reason) => Ended.Add((sessionId, reason));

        public Task<IReadOnlyList<RecordingSessionInfo>> ListSessionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RecordingSessionInfo>>(Begun);

        public Task<bool> FlushAsync(TimeSpan timeout) => Task.FromResult(true);

        public Task ShutdownAsync(TimeSpan timeout) => Task.CompletedTask;

        public IEnumerable<RecordedMeasurement> Measurements(Guid session) => Items.OfType<RecordedMeasurement>().Where(m => m.SessionId == session);

        public IEnumerable<RecordedEvent> Events(Guid session) => Items.OfType<RecordedEvent>().Where(e => e.SessionId == session);
    }

    private static readonly DateTimeOffset Wall = new(2026, 12, 18, 15, 0, 0, TimeSpan.Zero);
    private readonly FakeClock _clock = new();
    private readonly ManualTime _time = new() { Now = Wall };
    private readonly PulseCore _core;
    private readonly ScriptedIpv4Reader _reader = new();
    private readonly FakeStore _store = new();
    private Func<ProbeRequest, ProbeResponse> _icmp = _ => ProbeResponse.Success(TimeSpan.FromMilliseconds(6));

    private readonly FakeProbe _icmpProbe;
    private readonly FakeProbe _dnsProbe = FakeProbe.Responding(ProbeKind.Dns, 1);

    public PulsatorRecordingTests()
    {
        _icmpProbe = new FakeProbe(ProbeKind.Internet, (r, _) => Task.FromResult(_icmp(r))); // one transport: equivalent requests share a stream
        _core = new PulseCore(_clock, _time, new PulseCoreOptions { ManualScheduling = true });
        _reader.Set(Adapters.EthernetId, Snap4.Dhcp(Adapters.EthernetId, "192.0.2.37", "192.0.2.1"));
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _core.DisposeAsync();

    private PulsatorServices Services => new()
    {
        Pulse = _core,
        Adapters = () => [Adapters.Ethernet, Adapters.Wifi],
        Reader = _reader,
        Icmp = _icmpProbe,
        Dns = _dnsProbe,
        Confirm = _ => true,
        ReadInterval = TimeSpan.FromSeconds(1),
        Recording = _store,
    };

    private async Task Pump(int ticks, params PulsatorViewModel[] pulsators)
    {
        for (var i = 0; i < ticks; i++)
        {
            _clock.Elapsed += TimeSpan.FromMilliseconds(100);
            _time.Now += TimeSpan.FromMilliseconds(100);
            foreach (var p in pulsators)
            {
                p.Tick();
            }

            _core.RunDue();
            await Task.Delay(5);
            foreach (var p in pulsators)
            {
                p.Tick();
            }
        }
    }

    private async Task<PulsatorViewModel> Open(bool play = true)
    {
        var pulsator = new PulsatorViewModel(Guid.NewGuid(), Adapters.EthernetId, Services);
        await Pump(3, pulsator);
        if (play)
        {
            pulsator.Play();
            await Pump(25, pulsator);
        }

        return pulsator;
    }

    private static void Record(PulsatorViewModel p, string? name = null, bool preRoll = false)
    {
        p.ToggleRecordPanelCommand.Execute(null);
        Assert.True(p.IsRecordPanelOpen);
        if (name is not null)
        {
            p.RecordingName = name;
        }

        p.RecordPreRoll = preRoll;
        p.StartRecordingCommand.Execute(null);
    }

    [Fact]
    public async Task Nothing_is_recorded_without_an_explicit_record()
    {
        using var pulsator = await Open();
        pulsator.PresentationMode = ModulePresentationMode.Advanced;
        pulsator.FreezeCommand.Execute(null);
        await Pump(30, pulsator);
        Assert.Empty(_store.Begun); // opening, monitoring, mode, view: never a recording
        Assert.Empty(_store.Items);
        Assert.False(pulsator.IsRecording);
        Assert.Equal("●", pulsator.RecordGlyph);
    }

    [Fact]
    public async Task Record_and_stop_write_real_samples_with_identity_and_utc()
    {
        using var pulsator = await Open();
        Record(pulsator, "Hall A — rehearsal");
        Assert.True(pulsator.IsRecording);
        Assert.False(pulsator.IsRecordPanelOpen);
        Assert.Equal("■", pulsator.RecordGlyph);
        var session = Assert.Single(_store.Begun);
        Assert.Equal("Hall A — rehearsal", session.Name);
        Assert.Equal("pulsator", session.ModuleKind);
        Assert.Equal(pulsator.InstanceId, session.ModuleInstanceId);
        Assert.Equal(Adapters.EthernetId, session.InterfaceId);
        Assert.Equal(TimeSpan.Zero, session.PreRoll);
        Assert.Contains("Gateway ICMP 192.0.2.1", session.Context, StringComparison.Ordinal);
        Assert.Equal(_time.GetUtcNow(), session.StartUtc);

        _icmp = r => r.Context.Target == "1.1.1.1" ? ProbeResponse.Timeout : ProbeResponse.Success(TimeSpan.FromMilliseconds(6));
        await Pump(30, pulsator);
        Assert.StartsWith("● REC 00:0", pulsator.RecordingText, StringComparison.Ordinal);
        pulsator.StopRecordingCommand.Execute(null);
        Assert.False(pulsator.IsRecording);
        Assert.Equal((session.Id, "stopped by the user"), Assert.Single(_store.Ended));

        var measured = _store.Measurements(session.Id).ToArray();
        Assert.NotEmpty(measured);
        Assert.All(measured, m =>
        {
            Assert.False(m.PreRoll);
            Assert.True(m.SentUtc >= session.StartUtc - TimeSpan.FromSeconds(2) && m.SentUtc <= _time.GetUtcNow());
            Assert.NotEqual(Guid.Empty, m.ContextId);
            if (m.Outcome == "Success")
            {
                Assert.True(m.RoundTripMs > 0);
            }
            else
            {
                Assert.Null(m.RoundTripMs); // a failure never gets an RTT (and never 0)
            }
        });
        Assert.Contains(measured, m => m.Probe == "Internet" && m.Outcome == "Timeout");
        Assert.Equal(measured.Length, measured.Select(m => (m.Consumer, m.ContextId, m.Sequence)).Distinct().Count()); // each sample once
        Assert.Contains(_store.Events(session.Id), e => e.Kind == nameof(ChartEventKind.Failure) && e.Probe == "Internet" && e.Evidence == "measured ICMP echo");

        var count = _store.Items.Count;
        await Pump(20, pulsator);
        Assert.Equal(count, _store.Items.Count); // stopped: nothing more
    }

    [Fact]
    public async Task Record_never_starts_monitoring_and_records_the_boundaries_honestly()
    {
        using var pulsator = await Open(play: false);
        var dispatches = _core.TotalDispatches;
        Record(pulsator);
        await Pump(30, pulsator);
        Assert.Equal(PulsatorRunState.Stopped, pulsator.RunState); // no silent traffic
        Assert.Equal(dispatches, _core.TotalDispatches);
        var session = Assert.Single(_store.Begun).Id;
        Assert.Empty(_store.Measurements(session));
        Assert.Contains("nothing measured until Play", pulsator.RecordingText, StringComparison.Ordinal);
        Assert.Contains(_store.Events(session), e => e.Text == "Recording started" && e.Detail!.Contains("monitoring stopped", StringComparison.Ordinal));

        pulsator.Play();
        await Pump(20, pulsator);
        pulsator.Pause();
        var atPause = _store.Measurements(session).Count();
        await Pump(30, pulsator);
        Assert.Equal(atPause, _store.Measurements(session).Count()); // paused: a gap, nothing fabricated
        pulsator.Play();
        await Pump(20, pulsator);
        Assert.True(_store.Measurements(session).Count() > atPause);
        var texts = _store.Events(session).Select(e => e.Text).ToArray();
        Assert.Contains("Paused by the user", texts);
        Assert.Contains(texts, t => t.StartsWith("Resumed", StringComparison.Ordinal) || t.StartsWith("Started", StringComparison.Ordinal));
        Assert.True(pulsator.IsRecording); // monitoring changes never stop or start the recording
    }

    [Fact]
    public async Task An_observed_outage_is_recorded_as_a_span_never_as_samples()
    {
        using var pulsator = await Open();
        Record(pulsator);
        var session = _store.Begun[0].Id;
        var before = _store.Measurements(session).Count();
        _reader.Set(Adapters.EthernetId, Snap4.Down(Adapters.EthernetId));
        await Pump(200, pulsator);
        _reader.Set(Adapters.EthernetId, Snap4.Dhcp(Adapters.EthernetId, "192.0.2.37", "192.0.2.1"));
        await Pump(30, pulsator);

        var spans = _store.Items.OfType<RecordedOutage>().Where(o => o.SessionId == session).ToArray();
        Assert.True(spans.Length >= 2); // opened, then updated when it ended
        Assert.All(spans, o => Assert.Equal(spans[0].StartUtc, o.StartUtc));
        var last = spans[^1];
        Assert.Equal(nameof(OutageKind.LinkDown), last.Kind);
        Assert.Equal(nameof(OutageEnd.Restored), last.EndKind);
        Assert.InRange((last.EndUtc!.Value - last.StartUtc).TotalSeconds, 18, 22);
        Assert.Contains("detected by", last.Evidence, StringComparison.Ordinal);
        var during = _store.Measurements(session).Where(m => m.SentUtc > last.StartUtc.AddSeconds(2) && m.SentUtc < last.EndUtc.Value.AddSeconds(-2));
        Assert.Empty(during); // nothing measured or invented during the outage
        Assert.DoesNotContain(_store.Measurements(session), m => m.RoundTripMs == 0);
        Assert.True(_store.Measurements(session).Count() > before);
    }

    [Fact]
    public async Task Pre_roll_is_explicit_bounded_and_marked()
    {
        using var pulsator = await Open();
        await Pump(900, pulsator); // ~90 s of history in memory
        Record(pulsator, preRoll: true);
        var session = Assert.Single(_store.Begun);
        Assert.Equal(PulsatorRecorder.PreRollSpan, session.PreRoll);
        var pre = _store.Measurements(session.Id).Where(m => m.PreRoll).ToArray();
        Assert.NotEmpty(pre);
        Assert.All(pre, m => Assert.True(m.SentUtc >= session.StartUtc - PulsatorRecorder.PreRollSpan - TimeSpan.FromSeconds(1))); // ≤ 60 s
        Assert.True(pre.Min(m => m.SentUtc) > session.StartUtc - TimeSpan.FromSeconds(62));
        pulsator.StopRecordingCommand.Execute(null);

        Record(pulsator); // default off again
        Assert.False(pulsator.RecordPreRoll);
        Assert.DoesNotContain(_store.Measurements(_store.Begun[1].Id), m => m.PreRoll);
    }

    [Fact]
    public async Task One_recorder_per_instance_across_modes_and_hosts_and_shared_samples_keep_their_attribution()
    {
        using var a = await Open();
        using var b = await Open();
        Record(a, "A");
        Record(b, "B");
        a.PresentationMode = ModulePresentationMode.Advanced; // mode / host switches change the view, not the recording
        a.IsFloating = !a.IsFloating;
        await Pump(30, a, b);
        Assert.True(a.IsRecording && b.IsRecording);
        Assert.Equal(2, _store.Begun.Count);

        var sa = _store.Measurements(_store.Begun[0].Id).Where(m => m.Probe == "Gateway").ToArray();
        var sb = _store.Measurements(_store.Begun[1].Id).Where(m => m.Probe == "Gateway").ToArray();
        var shared = sa.Select(m => (m.ContextId, m.Sequence)).Intersect(sb.Select(m => (m.ContextId, m.Sequence))).ToArray();
        Assert.NotEmpty(shared); // the same physical samples (one shared stream) …
        Assert.All(sa, m => Assert.StartsWith($"pulsator:{a.InstanceId:N}:", m.Consumer, StringComparison.Ordinal)); // … attributed per consumer
        Assert.All(sb, m => Assert.StartsWith($"pulsator:{b.InstanceId:N}:", m.Consumer, StringComparison.Ordinal));

        a.StopRecordingCommand.Execute(null);
        Assert.True(b.IsRecording); // independent
    }

    [Fact]
    public async Task Recording_never_resumes_after_a_restart_and_closing_finalizes()
    {
        var pulsator = await Open();
        Record(pulsator);
        var json = pulsator.ToJson().ToJsonString();
        Assert.DoesNotContain("record", json, StringComparison.OrdinalIgnoreCase);
        using (var restored = PulsatorViewModel.FromJson(JsonNode.Parse(json), Services)!)
        {
            await Pump(10, restored);
            Assert.False(restored.IsRecording);
        }

        pulsator.Dispose();
        Assert.Equal("Pulsator closed", Assert.Single(_store.Ended).Reason);
        Assert.Single(_store.Begun); // the restored instance never began a session
    }

    [Fact]
    public async Task A_storage_failure_stops_the_recording_visibly_and_monitoring_continues()
    {
        using var pulsator = await Open();
        _store.Current = new RecordingStoreStatus(RecordingStoreHealth.Failed, "Recording disabled: the disk is full (write). Monitoring continues.", 0, 3, 0, null);
        Record(pulsator);
        Assert.False(pulsator.IsRecording);
        Assert.Contains("disk is full", pulsator.RecordingError, StringComparison.Ordinal);
        Assert.True(pulsator.IsRecordPanelOpen); // the user sees why

        _store.Current = RecordingStoreStatus.Idle(null);
        pulsator.StartRecordingCommand.Execute(null);
        Assert.True(pulsator.IsRecording);
        _store.Current = new RecordingStoreStatus(RecordingStoreHealth.Failed, "Recording disabled: the recording database is read-only (write). Monitoring continues.", 0, 1, 0, null);
        var dispatches = _core.TotalDispatches;
        await Pump(20, pulsator);
        Assert.False(pulsator.IsRecording);
        Assert.Contains("read-only", pulsator.RecordingText, StringComparison.Ordinal);
        Assert.Equal(PulsatorRunState.Running, pulsator.RunState);
        Assert.True(_core.TotalDispatches > dispatches);

        _store.Current = RecordingStoreStatus.Idle(null);
        _store.Refuse = true; // a full queue: counted, never blocking
        pulsator.StartRecordingCommand.Execute(null);
        await Pump(20, pulsator);
        Assert.True(pulsator.Recorder.Refused > 0);
        Assert.Equal(0, pulsator.Recorder.Written);
    }
}
