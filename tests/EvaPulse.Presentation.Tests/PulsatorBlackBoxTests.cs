using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Pulse;
using EvaPulse.Core.Recording;
using EvaPulse.Presentation.Chart;
using EvaPulse.Presentation.Pulsator;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;
using EvaPulse.Storage;
using Microsoft.Data.Sqlite;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// 6.5-m4.1 — Black Box acceptance fix, checked end to end against real SQLite (temporary databases): one observed outage
/// is ONE row for its whole life while the wall clock drifts and its kind changes; a finalized session has no stale Open
/// row; stopping while down is "observation ended", never a recovery; a crash keeps the uncertainty; Rec starts at once.
/// Synthetic documentation addresses, fake clocks and transports.
/// </summary>
public sealed class PulsatorBlackBoxTests : IAsyncLifetime, IDisposable
{
    private static readonly DateTimeOffset Wall = new(2026, 12, 18, 16, 0, 0, TimeSpan.Zero);
    private readonly FakeClock _clock = new();
    private readonly ManualTime _time = new() { Now = Wall };
    private readonly PulseCore _core;
    private readonly ScriptedIpv4Reader _reader = new();
    private readonly FakeProbe _icmp = new(ProbeKind.Internet, (_, _) => Task.FromResult(ProbeResponse.Success(TimeSpan.FromMilliseconds(6))));
    private readonly FakeProbe _dns = FakeProbe.Responding(ProbeKind.Dns, 1);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "evapulse-bb-" + Guid.NewGuid().ToString("N"));
    private IReadOnlyList<NetworkAdapterInfo> _adapters = [Adapters.Ethernet, Adapters.Wifi];
    private int _tick;
    private RecordingWriter? _writer;

    public PulsatorBlackBoxTests()
    {
        _core = new PulseCore(_clock, _time, new PulseCoreOptions { ManualScheduling = true });
        _reader.Set(Adapters.EthernetId, Up());
    }

    private string DbPath => Path.Combine(_folder, SqliteRecordingSink.FileName);

    private static Ipv4Snapshot Up() => Snap4.Dhcp(Adapters.EthernetId, "192.0.2.37", "192.0.2.1");

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_writer is not null)
        {
            await _writer.ShutdownAsync(TimeSpan.FromSeconds(5));
            _writer.Dispose();
        }

        await _core.DisposeAsync();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // temporary folder
        }
    }

    private IRecordingStore Store => _writer ??= new RecordingWriter(() => new SqliteRecordingSink(DbPath));

    private PulsatorServices Services => new()
    {
        Pulse = _core,
        Adapters = () => _adapters,
        Reader = _reader,
        Icmp = _icmp,
        Dns = _dns,
        Confirm = _ => true,
        ReadInterval = TimeSpan.FromSeconds(1),
        Recording = Store,
    };

    /// <summary>The wall clock drifts against the monotonic clock by tens to hundreds of microseconds per tick (as on Windows).</summary>
    private async Task Pump(int ticks, params PulsatorViewModel[] pulsators)
    {
        for (var i = 0; i < ticks; i++)
        {
            _tick++;
            _clock.Elapsed += TimeSpan.FromMilliseconds(100);
            _time.Now += TimeSpan.FromMilliseconds(100) + TimeSpan.FromTicks((_tick % 7) * 373 - 1100); // ±0.1 ms drift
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

    private async Task<PulsatorViewModel> Running()
    {
        var pulsator = new PulsatorViewModel(Guid.NewGuid(), Adapters.EthernetId, Services);
        await Pump(3, pulsator);
        pulsator.Play();
        await Pump(25, pulsator);
        return pulsator;
    }

    private async Task<List<(string Session, string Start, string? End, string Kind, string EndKind, string? Reason)>> Outages()
    {
        Assert.True(await _writer!.FlushAsync(TimeSpan.FromSeconds(10)));
        var rows = new List<(string, string, string?, string, string, string?)>();
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT session_id, start_utc, end_utc, kind, end_kind, end_reason FROM outage ORDER BY start_utc;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            rows.Add((r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)));
        }

        return rows;
    }

    private long Scalar(string sql)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task One_observed_outage_is_one_row_while_the_clock_drifts_and_its_kind_changes()
    {
        using var pulsator = await Running();
        pulsator.RecordCommand.Execute(null); // m4.1: Rec starts at once
        Assert.True(pulsator.IsRecording);
        Assert.False(pulsator.IsRecordPanelOpen);

        _reader.Set(Adapters.EthernetId, Snap4.Down(Adapters.EthernetId)); // link down …
        await Pump(60, pulsator);
        _adapters = [Adapters.Wifi]; // … then the adapter disappears (same interruption)
        _reader.Set(Adapters.EthernetId, null);
        await Pump(80, pulsator);
        _adapters = [Adapters.Ethernet, Adapters.Wifi];
        _reader.Set(Adapters.EthernetId, Up());
        pulsator.RefreshAdapters();
        await Pump(40, pulsator);
        Assert.Single(pulsator.Outages.All()); // one logical outage in the Pulsator …

        pulsator.RecordCommand.Execute(null); // Rec again = stop
        Assert.False(pulsator.IsRecording);
        var row = Assert.Single(await Outages()); // … and exactly one row in SQLite (m4 wrote three)
        Assert.Equal(nameof(OutageKind.AdapterUnavailable), row.Kind);
        Assert.Equal(nameof(OutageEnd.Restored), row.EndKind);
        Assert.NotNull(row.End);
        Assert.InRange((SqliteRecordingSink.ParseUtc(row.End!) - SqliteRecordingSink.ParseUtc(row.Start)).TotalSeconds, 12, 16);
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM outage WHERE end_kind = 'Open';"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM session WHERE state = 'Finalized';"));
    }

    [Fact]
    public async Task Stopping_the_recording_while_down_ends_the_observation_not_the_outage()
    {
        using var pulsator = await Running();
        pulsator.RecordCommand.Execute(null);
        _reader.Set(Adapters.EthernetId, Snap4.Down(Adapters.EthernetId));
        await Pump(50, pulsator);
        pulsator.StopRecordingCommand.Execute(null);
        Assert.True(pulsator.HasOutage); // the network is still down: the live span stays open

        var row = Assert.Single(await Outages());
        Assert.Equal(nameof(OutageEnd.ObservationEnded), row.EndKind); // never "Restored"
        Assert.Equal("recording stopped while the interface was still down", row.Reason);
        Assert.NotNull(row.End);
    }

    [Fact]
    public async Task Distinct_outages_close_together_stay_distinct_and_sessions_keep_their_own_rows()
    {
        using var a = await Running();
        using var b = new PulsatorViewModel(Guid.NewGuid(), Adapters.EthernetId, Services);
        b.Play();
        await Pump(20, a, b);
        a.RecordCommand.Execute(null);
        b.RecordCommand.Execute(null);
        for (var i = 0; i < 2; i++)
        {
            _reader.Set(Adapters.EthernetId, Snap4.Down(Adapters.EthernetId));
            await Pump(25, a, b);
            _reader.Set(Adapters.EthernetId, Up());
            await Pump(15, a, b);
        }

        a.RecordCommand.Execute(null);
        b.RecordCommand.Execute(null);
        var rows = await Outages();
        Assert.Equal(4, rows.Count); // two real outages × two sessions — not merged by proximity, not multiplied
        Assert.All(rows.GroupBy(r => r.Session), g => Assert.Equal(2, g.Select(r => r.Start).Distinct().Count()));
        Assert.All(rows, r => Assert.Equal(nameof(OutageEnd.Restored), r.EndKind));
    }

    [Fact]
    public async Task A_crash_keeps_the_outage_uncertain_and_a_finalized_session_never_keeps_an_open_row()
    {
        var pulsator = await Running();
        pulsator.RecordCommand.Execute(null);
        _reader.Set(Adapters.EthernetId, Snap4.Down(Adapters.EthernetId));
        await Pump(30, pulsator);
        Assert.True(await _writer!.FlushAsync(TimeSpan.FromSeconds(10)));
        _writer.Dispose(); // the process "dies": no Stop, no finalization
        _writer = null;
        SqliteConnection.ClearAllPools();

        using (var sink = new SqliteRecordingSink(DbPath))
        {
            sink.Open(); // next start
            var session = Assert.Single(sink.ListSessions());
            Assert.Equal(RecordingSessionState.Interrupted, session.State);
        }

        var row = Assert.Single(await OutagesAfterReopen());
        Assert.Equal("Open", row.EndKind); // the end was not observed: kept unknown, no invented recovery
        Assert.Null(row.End);
        GC.KeepAlive(pulsator); // not disposed: a crashed process finalizes nothing
    }

    private async Task<List<(string Session, string Start, string? End, string Kind, string EndKind, string? Reason)>> OutagesAfterReopen()
    {
        _writer = new RecordingWriter(() => new SqliteRecordingSink(DbPath));
        _ = await _writer.ListSessionsAsync(); // opens the existing store
        return await Outages();
    }

    [Fact]
    public async Task Only_attempts_sent_from_record_on_belong_to_the_session_without_pre_roll()
    {
        using var pulsator = await Running();
        // an attempt is sent and completes, Record is pressed, then the Pulsator reads it (in flight at Record)
        _clock.Elapsed += TimeSpan.FromMilliseconds(100);
        _time.Now += TimeSpan.FromMilliseconds(100);
        pulsator.Tick();
        _core.RunDue();
        await Task.Delay(5);
        _clock.Elapsed += TimeSpan.FromMilliseconds(15);
        _time.Now += TimeSpan.FromMilliseconds(15);
        pulsator.RecordCommand.Execute(null);
        await Pump(30, pulsator);
        pulsator.RecordCommand.Execute(null);
        Assert.True(await _writer!.FlushAsync(TimeSpan.FromSeconds(10)));

        Assert.True(Scalar("SELECT COUNT(*) FROM session_measurement;") > 0);
        Assert.Equal(0, Scalar("""
            SELECT COUNT(*) FROM session_measurement sm JOIN measurement m ON m.id = sm.measurement_id JOIN session s ON s.id = sm.session_id
            WHERE m.sent_utc < s.start_utc AND sm.preroll = 0;
            """)); // no backfill before Record
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM event e JOIN session s ON s.id = e.session_id WHERE e.at_utc < s.start_utc AND e.preroll = 0;"));
    }

    [Fact]
    public async Task Rec_starts_at_once_with_defaults_and_options_stay_explicit()
    {
        using var pulsator = await Running();
        pulsator.ToggleRecordPanelCommand.Execute(null); // "Record options…"
        Assert.True(pulsator.IsRecordPanelOpen);
        Assert.False(pulsator.IsRecording); // opening options records nothing
        pulsator.CancelRecordPanelCommand.Execute(null);
        Assert.False(pulsator.IsRecordPanelOpen);

        pulsator.RecordCommand.Execute(null);
        Assert.True(pulsator.IsRecording);
        Assert.Equal("■", pulsator.RecordGlyph);
        Assert.StartsWith("● REC", pulsator.RecordingStatus, StringComparison.Ordinal);
        pulsator.PresentationMode = ModulePresentationMode.Advanced; // the same recording in the other mode / host
        pulsator.IsFloating = !pulsator.IsFloating;
        await Pump(10, pulsator);
        Assert.True(pulsator.IsRecording);
        pulsator.RecordCommand.Execute(null);
        Assert.False(pulsator.IsRecording);
        Assert.Equal(string.Empty, pulsator.RecordingStatus); // idle: no line at all

        var sessions = await _writer!.ListSessionsAsync();
        var session = Assert.Single(sessions);
        Assert.StartsWith("Pulsator ", session.Name, StringComparison.Ordinal); // automatic name
        Assert.Equal(TimeSpan.Zero, session.PreRoll); // pre-roll off unless chosen in the options
        Assert.Equal(RecordingSessionState.Finalized, session.State);
    }
}
