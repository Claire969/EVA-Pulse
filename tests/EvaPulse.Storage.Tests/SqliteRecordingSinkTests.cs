using EvaPulse.Core.Recording;
using Microsoft.Data.Sqlite;

namespace EvaPulse.Storage.Tests;

/// <summary>
/// 6.5-m4 — the SQLite recording sink on isolated temporary databases: created only by Record, versioned schema,
/// de-duplicated measurements with attribution, honest outage / gap storage, interrupted-session recovery, safe refusal
/// of newer or damaged files, migration with backup and rollback, retention with protection. Synthetic data only.
/// </summary>
public sealed class SqliteRecordingSinkTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 16, 0, 0, TimeSpan.Zero);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "evapulse-rec-" + Guid.NewGuid().ToString("N"));

    private string DbPath => Path.Combine(_folder, "Recordings", SqliteRecordingSink.FileName);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // best effort: temporary folder
        }
    }

    private static RecordingSessionInfo Session(string name = "Pulsator Ethernet — test", DateTimeOffset? start = null, bool isProtected = false) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        ModuleKind = "pulsator",
        ModuleInstanceId = Guid.NewGuid(),
        StartUtc = start ?? T0,
        InterfaceId = "{00000000-0000-0000-0000-0000000000E1}",
        InterfaceName = "Ethernet",
        Context = "Gateway ICMP 192.0.2.1 every 1 s; Upstream ICMP 198.51.100.1 every 1 s; Internet ICMP 203.0.113.10 every 1 s",
        Protected = isProtected,
    };

    private static RecordedMeasurement M(Guid session, Guid context, long seq, string consumer = "pulsator:a:gateway", double? rtt = 4.2,
        string outcome = "Success", DateTimeOffset? at = null) =>
        new(session, consumer, "Gateway", context, seq, at ?? T0.AddSeconds(seq), "192.0.2.1", "ICMP", outcome, rtt);

    private long Count(string sql)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private SqliteRecordingSink Open()
    {
        var sink = new SqliteRecordingSink(DbPath);
        sink.Open();
        return sink;
    }

    [Fact]
    public async Task The_database_is_created_by_the_first_record_and_not_before()
    {
        using var writer = new RecordingWriter(() => new SqliteRecordingSink(DbPath));
        Assert.Empty(await writer.ListSessionsAsync());
        Assert.False(File.Exists(DbPath)); // default: no file, no folder content, no write
        Assert.False(Directory.Exists(Path.GetDirectoryName(DbPath)));

        var session = Session();
        writer.Begin(session);
        writer.Enqueue(M(session.Id, Guid.NewGuid(), 1));
        writer.End(session.Id, T0.AddMinutes(1), "stopped by the user");
        Assert.True(await writer.FlushAsync(TimeSpan.FromSeconds(10)));
        Assert.True(File.Exists(DbPath));
        var stored = Assert.Single(await writer.ListSessionsAsync());
        Assert.Equal(RecordingSessionState.Finalized, stored.State);
        Assert.Equal(T0.AddMinutes(1), stored.EndUtc);
        Assert.Equal("stopped by the user", stored.EndReason);
        Assert.Equal(1, stored.Measurements);
        Assert.Equal(RecordingSchema.Version, stored.SchemaVersion);
        await writer.ShutdownAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RecordingSchema.Version, Count("PRAGMA user_version;"));
    }

    [Fact]
    public void Shared_measurements_are_stored_once_with_each_attribution_and_distinct_samples_are_kept()
    {
        var context = Guid.NewGuid();
        var a = Session("A");
        var b = Session("B");
        using (var sink = Open())
        {
            sink.Write([new RecordingBegin(a), new RecordingBegin(b)]);
            sink.Write([
                M(a.Id, context, 1, "pulsator:a:gateway"),
                M(b.Id, context, 1, "pulsator:b:gateway"),   // the same physical sample seen by another Pulsator
                M(a.Id, context, 1, "pulsator:a:gateway"),   // the same delivery twice: no duplicate
                M(a.Id, context, 2, at: T0.AddSeconds(1)),     // a distinct sample sharing the timestamp of #1
                M(a.Id, Guid.NewGuid(), 1),                    // same sequence, another context: distinct
                M(a.Id, context, 3, rtt: null, outcome: "Timeout"),
            ]);
            var sessions = sink.ListSessions().ToDictionary(s => s.Name);
            Assert.Equal(4, sessions["A"].Measurements);
            Assert.Equal(1, sessions["B"].Measurements); // no cross-session leakage
        }

        Assert.Equal(4, Count("SELECT COUNT(*) FROM measurement;"));
        Assert.Equal(5, Count("SELECT COUNT(*) FROM session_measurement;"));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM measurement WHERE outcome = 'Timeout' AND rtt_ms IS NULL;")); // never RTT 0
        Assert.Equal(0, Count("SELECT COUNT(*) FROM measurement WHERE rtt_ms = 0;"));
    }

    [Fact]
    public void Events_outages_and_gaps_are_stored_as_observed_in_utc()
    {
        var s = Session();
        var start = T0.AddTicks(301_234_567); // 30.1234567 s, exact to the tick (no floating-point rounding)
        using (var sink = Open())
        {
            sink.Write([
                new RecordingBegin(s),
                new RecordedEvent(s.Id, T0.AddSeconds(5), "UserAction", "Paused by the user", Evidence: "user action"),
                new RecordedOutage(s.Id, start, null, "LinkDown", "Open", null, true, "Ethernet", "Windows interface data, detected by a 1 s read"),
            ]);
            sink.Write([
                new RecordedOutage(s.Id, start, start.AddSeconds(20), "LinkDown", "Restored", null, true, "Ethernet", "Windows interface data, detected by a 1 s read"),
                new RecordingGap(s.Id, T0.AddSeconds(60), T0.AddSeconds(70), 12, "writer overload"),
            ]);
            var stored = Assert.Single(sink.ListSessions());
            Assert.Equal(12, stored.Lost);
            Assert.Equal(1, stored.Events);
        }

        Assert.Equal(1, Count("SELECT COUNT(*) FROM outage;")); // one span, updated — not two
        Assert.Equal(1, Count("SELECT COUNT(*) FROM outage WHERE end_kind = 'Restored' AND end_utc = '2026-12-18T16:00:50.1234567Z';"));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM outage WHERE start_utc = '2026-12-18T16:00:30.1234567Z';"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM measurement;")); // an outage never creates a measurement
        Assert.Equal(1, Count("SELECT COUNT(*) FROM gap WHERE items = 12;"));
    }

    [Fact]
    public void The_bundled_native_sqlite_is_not_affected_by_CVE_2025_6965()
    {
        using var c = new SqliteConnection("Data Source=:memory:");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT sqlite_version();";
        var version = Version.Parse((string)cmd.ExecuteScalar()!);
        Console.WriteLine($"Native SQLite loaded by the tests: {version}");
        Assert.True(version >= new Version(3, 50, 2), $"SQLite {version} is older than 3.50.2 (CVE-2025-6965)");
    }

    [Fact]
    public void Finalizing_a_session_never_leaves_an_open_outage_row()
    {
        var s = Session();
        var start = T0.AddTicks(123_456_789);
        using (var sink = Open())
        {
            sink.Write([
                new RecordingBegin(s),
                new RecordedOutage(s.Id, start, null, "LinkDown", "Open", null, true, "Ethernet", "Windows interface data, detected by a 1 s read"),
                new RecordedOutage(s.Id, start, null, "AdapterUnavailable", "Open", null, true, "Ethernet", "adapter absent from Windows' adapter list"),
                new RecordingEnd(s.Id, T0.AddMinutes(2), "stopped by the user"),
            ]);
        }

        Assert.Equal(1, Count("SELECT COUNT(*) FROM outage;")); // same identity: one row, its kind updated
        Assert.Equal(1, Count("SELECT COUNT(*) FROM outage WHERE kind = 'AdapterUnavailable' AND end_kind = 'ObservationEnded' AND end_utc = '2026-12-18T16:02:00.0000000Z';"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM outage WHERE end_kind = 'Open';"));
    }

    [Fact]
    public void A_session_left_open_by_an_ended_process_is_marked_interrupted()
    {
        var crashed = Session("crashed");
        using (var sink = Open())
        {
            sink.Write([new RecordingBegin(crashed), M(crashed.Id, Guid.NewGuid(), 5)]);
        } // no End: the process "ends"

        using (var sink = Open())
        {
            var stored = Assert.Single(sink.ListSessions());
            Assert.Equal(RecordingSessionState.Interrupted, stored.State);
            Assert.Equal(T0.AddSeconds(5), stored.EndUtc); // the last recorded item, not an invented end
            Assert.Contains("without finalizing", stored.EndReason, StringComparison.Ordinal);
            Assert.Equal(1, stored.Measurements); // the data written before is preserved
        }
    }

    [Fact]
    public void A_newer_schema_or_a_damaged_file_is_left_untouched_and_refused()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DbPath)!);
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString()))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE future(x); PRAGMA user_version = 99;";
            cmd.ExecuteNonQuery();
        }

        var before = File.ReadAllBytes(DbPath);
        var newer = Assert.Throws<RecordingStorageException>(() => Open());
        Assert.True(newer.Fatal);
        Assert.Contains("newer EVA Pulse", newer.Message, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(DbPath));

        File.WriteAllText(DbPath, "this is not a database — synthetic test file");
        var garbage = File.ReadAllBytes(DbPath);
        var damaged = Assert.Throws<RecordingStorageException>(() => Open());
        Assert.True(damaged.Fatal);
        Assert.Equal(garbage, File.ReadAllBytes(DbPath)); // never deleted or "repaired"
    }

    [Fact]
    public void An_upgrade_backs_up_first_and_a_failed_migration_changes_nothing()
    {
        var s = Session();
        using (var sink = Open())
        {
            sink.Write([new RecordingBegin(s)]);
        }

        // m5: the built-in schema is now 2, so the test steps one version beyond it (2 → 3), same assertions.
        var current = SqliteRecordingSink.BuiltInMigrations.Max(m => m.Version);
        (int, string)[] broken = [.. SqliteRecordingSink.BuiltInMigrations, (current + 1, "ALTER TABLE session ADD COLUMN note TEXT; THIS IS NOT SQL;")];
        Assert.Throws<RecordingStorageException>(() => new SqliteRecordingSink(DbPath, broken).Open());
        Assert.Equal(current, Count("PRAGMA user_version;"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM pragma_table_info('session') WHERE name = 'note';")); // rolled back

        (int, string)[] upgrade = [.. SqliteRecordingSink.BuiltInMigrations, (current + 1, "ALTER TABLE session ADD COLUMN note TEXT;")];
        using (var sink = new SqliteRecordingSink(DbPath, upgrade))
        {
            sink.Open();
            Assert.Single(sink.ListSessions());
        }

        Assert.Equal(current + 1, Count("PRAGMA user_version;"));
        Assert.True(File.Exists(DbPath + $".v{current}.bak"));
    }

    [Fact]
    public void Retention_removes_old_sessions_but_never_open_protected_or_other_files()
    {
        var old = Session("old", T0.AddDays(-400));
        var kept = Session("protected", T0.AddDays(-400), isProtected: true);
        var open = Session("open", T0.AddDays(-400));
        var recent = Session("recent", DateTimeOffset.UtcNow.AddMinutes(-5));
        var other = Path.Combine(Path.GetDirectoryName(DbPath)!, "unrelated.txt");
        using (var sink = Open())
        {
            File.WriteAllText(other, "user file");
            var context = Guid.NewGuid();
            sink.Write([
                new RecordingBegin(old), new RecordingBegin(kept), new RecordingBegin(open), new RecordingBegin(recent),
                M(old.Id, context, 1), M(recent.Id, context, 2),
                new RecordingEnd(old.Id, old.StartUtc.AddHours(1), "stopped by the user"),
                new RecordingEnd(kept.Id, kept.StartUtc.AddHours(1), "stopped by the user"),
                new RecordingEnd(recent.Id, recent.StartUtc.AddMinutes(1), "stopped by the user"),
            ]);
            sink.ApplyRetention(new RecordingRetention(), [open.Id]);
            Assert.Equal(1, Count("SELECT COUNT(*) FROM measurement;")); // the removed session's own measurement went with it
            var names = sink.ListSessions().Select(x => x.Name).ToHashSet();
            Assert.DoesNotContain("old", names);
            Assert.Contains("protected", names);
            Assert.Contains("open", names);
            Assert.Contains("recent", names);

            sink.ApplyRetention(new RecordingRetention { MaxSessions = 1 }, [open.Id]);
            Assert.Contains("open", sink.ListSessions().Select(x => x.Name)); // the active session is never removed
        }

        // the count limit then also removed "recent" (only "open" and "protected" may stay): its measurement went too
        Assert.Equal(0, Count("SELECT COUNT(*) FROM measurement;"));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public async Task A_locked_database_is_a_counted_loss_not_a_hang()
    {
        var s = Session();
        using var writer = new RecordingWriter(() => new SqliteRecordingSink(DbPath));
        writer.Begin(s);
        Assert.True(await writer.FlushAsync(TimeSpan.FromSeconds(10)));

        using (var locker = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString()))
        {
            locker.Open();
            using var tx = locker.BeginTransaction();
            using (var cmd = locker.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO gap(session_id, from_utc, to_utc, items, reason) SELECT id, 'x', 'x', 0, 'lock' FROM session;"; // holds the write lock until rollback
                cmd.ExecuteNonQuery();
            }

            writer.Enqueue(M(s.Id, Guid.NewGuid(), 1));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.True(await writer.FlushAsync(TimeSpan.FromSeconds(30)));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20)); // bounded (busy timeout + one retry)
            Assert.Equal(RecordingStoreHealth.Degraded, writer.Status.Health);
            Assert.Equal(1, writer.Status.Lost);
            tx.Rollback();
        }

        await writer.ShutdownAsync(TimeSpan.FromSeconds(10));
    }
}
