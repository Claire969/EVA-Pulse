using EvaPulse.Core.Recording;
using Microsoft.Data.Sqlite;

namespace EvaPulse.Storage.Tests;

/// <summary>
/// 6.5-m5.1 — long sessions read by time window from SQLite (routine CI size: a 2 h synthetic event, 57 600 measurements;
/// the 8 h / 72 h scale is the separate benchmark). Guards against first-N truncation and misleading whole-session figures:
/// true bounds, exact per-probe statistics over every stored row, late data visible, raw zoom at the end, complete
/// streaming exports, an older database without the time index, cancellation, and the retention rules for long sessions.
/// </summary>
public sealed class LongSessionTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "evapulse-long-" + Guid.NewGuid().ToString("N"));

    private string DbPath => Path.Combine(_folder, SqliteRecordingSink.FileName);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // temporary
        }
    }

    private SyntheticRecording Generate(TimeSpan duration, (int Version, string Sql)[]? migrations = null, bool finalize = true)
    {
        Directory.CreateDirectory(_folder);
        using var sink = migrations is null ? new SqliteRecordingSink(DbPath) : new SqliteRecordingSink(DbPath, migrations);
        sink.Open();
        return SyntheticRecording.Write(sink, duration, finalize);
    }

    private static void AssertExact(SyntheticRecording data, IReadOnlyList<RecordedProbeStats> stats)
    {
        Assert.Equal(["Gateway", "Upstream", "Internet"], stats.Select(s => s.Probe));
        foreach (var s in stats)
        {
            var e = data.Expected[s.Probe];
            Assert.Equal(e.Sent, s.Sent);
            Assert.Equal(e.Answered, s.Answered);
            Assert.Equal(e.Failed, s.Failed);
            Assert.Equal(e.Local, s.LocalErrors);
            Assert.Equal(e.Max, s.MaxMs);
        }
    }

    [Fact]
    public async Task The_whole_session_is_visible_with_exact_figures_and_no_first_n_truncation()
    {
        var data = Generate(TimeSpan.FromHours(2));
        var archive = new SqliteRecordingArchive(DbPath);
        var overview = (await archive.OverviewAsync(data.Session.Id))!;
        Assert.Equal(data.First, overview.FirstUtc);
        Assert.Equal(data.Last, overview.LastUtc); // the true end, not the end of a loaded prefix
        Assert.Equal(data.Measurements, overview.Counts.Measurements);
        Assert.Equal(data.Events, overview.Counts.Events);
        Assert.True(overview.IndexedRanges);
        Assert.Single(overview.Outages);
        Assert.Single(overview.Gaps);

        var whole = (await archive.WindowAsync(data.Session.Id, new RecordingWindowRequest(overview.Whole, 800, 5_000)))!;
        Assert.False(whole.IsRaw);
        Assert.Equal(data.Measurements, whole.Measurements);
        AssertExact(data, whole.Stats); // every stored measurement, including the last minutes
        Assert.Contains(whole.Reduced, p => p.Probe == "Gateway" && p.Kind == ReducedPointKind.Latency && p.Value == 1500 && p.AtUtc == data.SpikeUtc);
        Assert.Equal(data.Expected.Values.Sum(e => e.Failed), whole.Reduced.Where(p => p.Kind == ReducedPointKind.Failure).Sum(p => p.Count));
        Assert.DoesNotContain(whole.Reduced, p => p.AtUtc > data.Outage.From && p.AtUtc < data.Outage.To); // nothing drawn inside the outage
        Assert.DoesNotContain(whole.Reduced, p => p.AtUtc > data.Pause.From && p.AtUtc < data.Pause.To); // nor inside the pause
        var resumed = whole.Reduced.Where(p => p.AtUtc >= data.Pause.To && p.Kind == ReducedPointKind.Latency).GroupBy(p => p.Probe).Select(g => g.First());
        Assert.All(resumed, p => Assert.True(p.BreakBefore)); // no line across the pause
        Assert.Equal(data.Events, whole.EventsInRange);
        Assert.Contains(whole.Reduced, p => p.AtUtc >= overview.LastUtc - TimeSpan.FromMinutes(1)); // the last minute is drawn
    }

    [Fact]
    public async Task Zooming_near_the_end_returns_the_raw_attempts_of_that_window_only()
    {
        var data = Generate(TimeSpan.FromHours(2));
        var archive = new SqliteRecordingArchive(DbPath);
        var range = new RecordingRange(data.SpikeUtc - TimeSpan.FromSeconds(30), data.SpikeUtc + TimeSpan.FromSeconds(30));
        var window = (await archive.WindowAsync(data.Session.Id, new RecordingWindowRequest(range, 800, 5_000)))!;
        Assert.True(window.IsRaw);
        Assert.Equal(301 + 61 + 121, window.Measurements); // 200 ms, 1 s and 500 ms probes over 60 s, both ends included
        Assert.All(window.Raw!, m => Assert.True(range.Contains(m.SentUtc)));
        Assert.Equal(window.Raw!.OrderBy(m => m.SentUtc).Select(m => m.SentUtc), window.Raw!.Select(m => m.SentUtc));
        Assert.Contains(window.Raw!, m => m.RoundTripMs == 1500);
        Assert.Equal(1500, window.Stats.Single(s => s.Probe == "Gateway").MaxMs);
        Assert.Contains(window.Raw!, m => m.Consumer.StartsWith("pulsator:", StringComparison.Ordinal) && m.Sequence > 0); // full rows when raw

        // [start, end) of the outage (a range is closed: the first attempts after it, at its end time, would be included)
        var during = (await archive.WindowAsync(data.Session.Id, new RecordingWindowRequest(new RecordingRange(data.Outage.From, data.Outage.To.AddTicks(-1)), 800, 5_000)))!;
        Assert.Equal(0, during.Measurements); // the outage holds no attempt: 0 sent, never "45 s of loss"
        Assert.All(during.Stats, s => Assert.Equal(0, s.Failed));

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => archive.WindowAsync(data.Session.Id, new RecordingWindowRequest(range), cancelled.Token));
    }

    [Fact]
    public async Task Exports_stream_every_row_of_the_session_or_of_a_range()
    {
        var data = Generate(TimeSpan.FromHours(2));
        var archive = new SqliteRecordingArchive(DbPath);
        var overview = (await archive.OverviewAsync(data.Session.Id))!;

        var text = new StringWriter();
        var csv = new RecordingCsvWriter(text);
        var progress = new List<double>();
        var counts = await archive.ReadAsync(data.Session.Id, null, csv, new SyncProgress(progress.Add));
        Assert.Equal(data.Measurements, csv.Rows);
        Assert.Equal(data.Measurements, counts!.Measurements);
        Assert.Equal(1, progress[^1]);
        Assert.True(progress.Count > 3);

        using var zipped = new MemoryStream();
        var range = new RecordingRange(data.Outage.From - TimeSpan.FromMinutes(1), data.Outage.To + TimeSpan.FromMinutes(1));
        using (var zip = new RecordingCsvArchiveWriter(zipped))
        {
            var inRange = await archive.ReadAsync(data.Session.Id, range, zip);
            Assert.Equal([inRange!.Measurements, 2L, 1L, 0L], zip.Rows); // link down / up events, the outage row, no gap in this range
            Assert.Equal((300 + 60 + 120) + (301 + 61 + 121), inRange.Measurements); // the minute before the outage + the minute after it (end inclusive)
        }

        using var file = new MemoryStream();
        using (var scratch = new MemoryStream())
        using (var writer = new PortableSessionFile.StreamingWriter(scratch, "EVA Pulse test", DateTimeOffset.UtcNow))
        {
            await archive.ReadAsync(data.Session.Id, null, writer);
            writer.Finish(file);
        }

        file.Position = 0;
        var read = PortableSessionFile.Read(file);
        Assert.Equal(data.Measurements, read.Measurements.Count); // complete, independent of any review window or limit
        Assert.Equal(overview.Counts.Events, read.Events.Count);
        Assert.Single(read.Outages);
        Assert.Single(read.Gaps);
    }

    [Fact]
    public async Task A_database_without_the_time_index_gives_the_same_results_and_is_not_modified_by_reading()
    {
        var data = Generate(TimeSpan.FromMinutes(30), SqliteRecordingSink.BuiltInMigrations.Where(m => m.Version <= 2).ToArray());
        SqliteConnection.ClearAllPools();
        var archive = new SqliteRecordingArchive(DbPath);
        var overview = (await archive.OverviewAsync(data.Session.Id))!;
        Assert.False(overview.IndexedRanges);
        Assert.Equal(data.First, overview.FirstUtc);
        Assert.Equal(data.Measurements, overview.Counts.Measurements);
        var whole = (await archive.WindowAsync(data.Session.Id, new RecordingWindowRequest(overview.Whole, 400, 2_000)))!;
        AssertExact(data, whole.Stats);

        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT (SELECT COUNT(*) FROM sqlite_master WHERE name = 'ix_measurement_sent') * 10 + (SELECT user_version FROM pragma_user_version);";
        Assert.Equal(2L, cmd.ExecuteScalar()); // still schema 2, no index: the archive never migrates or creates anything
    }

    [Fact]
    public void Retention_over_budget_never_removes_an_active_or_protected_session()
    {
        // Audit (m5.1): the 512 MB budget is checked at Begin / End. When one long recording alone exceeds it, retention
        // removes completed, unprotected sessions oldest first — never the active one, never a protected one. This test
        // documents that behaviour on a tiny budget; it is reported for decision, not changed here.
        Directory.CreateDirectory(_folder);
        using var sink = new SqliteRecordingSink(DbPath);
        sink.Open();
        SyntheticRecording.Write(sink, TimeSpan.FromMinutes(5), name: "old, completed");
        var kept = SyntheticRecording.Write(sink, TimeSpan.FromMinutes(5), name: "protected");
        Assert.True(sink.SetProtected(kept.Session.Id, true).Succeeded);
        var active = SyntheticRecording.Write(sink, TimeSpan.FromMinutes(30), finalize: false, name: "active long recording");
        sink.ApplyRetention(new RecordingRetention { MaxBytes = 1 }, [active.Session.Id]);
        var names = sink.ListSessions().Select(s => s.Name).ToArray();
        Assert.Contains("active long recording", names);
        Assert.Contains("protected", names);
        Assert.DoesNotContain("old, completed", names);
        Assert.Equal(active.Measurements, sink.ListSessions().Single(s => s.Name == "active long recording").Measurements);
    }

    /// <summary>Synchronous progress (no context posting) for assertions.</summary>
    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
