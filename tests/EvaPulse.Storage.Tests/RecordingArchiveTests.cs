using EvaPulse.Core.Recording;
using Microsoft.Data.Sqlite;

namespace EvaPulse.Storage.Tests;

/// <summary>
/// 6.5-m5 — archive (read-only) and maintenance (explicit actions) on temporary SQLite databases: no creation on read,
/// paging / sorting / filtering, snapshot reads while recording, rename / protect / delete rules with shared
/// measurements, import under a new id and namespace, schema 1 → 2 migration with backup. Synthetic data only.
/// </summary>
public sealed class RecordingArchiveTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 16, 0, 0, TimeSpan.Zero);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "evapulse-arch-" + Guid.NewGuid().ToString("N"));
    private RecordingWriter? _writer;

    private string DbPath => Path.Combine(_folder, SqliteRecordingSink.FileName);

    private RecordingWriter Writer => _writer ??= new RecordingWriter(() => new SqliteRecordingSink(DbPath));

    private SqliteRecordingArchive Archive => new(DbPath);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_writer is not null)
        {
            await _writer.ShutdownAsync(TimeSpan.FromSeconds(5));
            _writer.Dispose();
        }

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

    private static RecordingSessionInfo Session(string name, DateTimeOffset start, string iface = "Ethernet") => new()
    {
        Id = Guid.NewGuid(), Name = name, ModuleKind = "pulsator", ModuleInstanceId = Guid.NewGuid(), StartUtc = start, InterfaceName = iface,
        Context = "Gateway ICMP 192.0.2.1 every 1 s",
    };

    private async Task<RecordingSessionInfo> Recorded(string name, DateTimeOffset start, Guid context, int samples, bool end = true, string iface = "Ethernet")
    {
        var s = Session(name, start, iface);
        Writer.Begin(s);
        for (var i = 1; i <= samples; i++)
        {
            Writer.Enqueue(new RecordedMeasurement(s.Id, $"pulsator:{s.ModuleInstanceId:N}:gateway", "Gateway", context, i, start.AddSeconds(i), "192.0.2.1", "ICMP",
                i % 10 == 0 ? "Timeout" : "Success", i % 10 == 0 ? null : 5 + (i % 3)));
        }

        if (end)
        {
            Writer.End(s.Id, start.AddSeconds(samples + 1), "stopped by the user");
        }

        Assert.True(await Writer.FlushAsync(TimeSpan.FromSeconds(10)));
        return s;
    }

    [Fact]
    public async Task Reading_an_absent_store_creates_nothing()
    {
        Assert.False(Archive.Exists);
        Assert.Same(RecordingPage.Empty, await Archive.ListAsync(new RecordingQuery()));
        Assert.Null(await Archive.LoadAsync(Guid.NewGuid(), 1000));
        var refused = await Writer.RenameAsync(Guid.NewGuid(), "x"); // a metadata action on no store: refused, nothing created
        Assert.False(refused.Succeeded);
        Assert.False(File.Exists(DbPath));
        Assert.False(Directory.Exists(_folder));
    }

    [Fact]
    public async Task Sessions_are_listed_newest_first_paged_filtered_and_searched()
    {
        var context = Guid.NewGuid();
        await Recorded("Hall A — 100% check", T0, context, 5);
        await Recorded("Hall B", T0.AddHours(1), Guid.NewGuid(), 50, iface: "Wi-Fi");
        await Recorded("Open one", T0.AddHours(2), Guid.NewGuid(), 3, end: false);

        var all = await Archive.ListAsync(new RecordingQuery());
        Assert.Equal(["Open one", "Hall B", "Hall A — 100% check"], all.Sessions.Select(s => s.Name));
        Assert.Equal(RecordingSessionState.Recording, all.Sessions[0].State); // a live session is listed as such (snapshot)

        var page = await Archive.ListAsync(new RecordingQuery { Limit = 1, Offset = 1 });
        Assert.Equal(3, page.Total);
        Assert.Equal("Hall B", Assert.Single(page.Sessions).Name);

        Assert.Equal("Hall B", Assert.Single((await Archive.ListAsync(new RecordingQuery { Text = "wi-fi" })).Sessions).Name);
        Assert.Equal("Hall A — 100% check", Assert.Single((await Archive.ListAsync(new RecordingQuery { Text = "100%" })).Sessions).Name); // % is literal
        Assert.Empty((await Archive.ListAsync(new RecordingQuery { Text = "_" })).Sessions); // _ is literal
        Assert.Equal(2, (await Archive.ListAsync(new RecordingQuery { State = RecordingSessionState.Finalized })).Total);
        Assert.Equal("Hall B", (await Archive.ListAsync(new RecordingQuery { Sort = RecordingSort.LongestFirst })).Sessions[0].Name);
        Assert.Equal("Hall A — 100% check", (await Archive.ListAsync(new RecordingQuery { Sort = RecordingSort.Name })).Sessions[0].Name);
    }

    [Fact]
    public async Task A_session_loads_as_a_consistent_bounded_snapshot()
    {
        var s = await Recorded("Long", T0, Guid.NewGuid(), 3000);
        var data = await Archive.LoadAsync(s.Id, 1000);
        Assert.NotNull(data);
        Assert.True(data!.Truncated);
        Assert.Equal(1000, data.Measurements.Count);
        Assert.Equal(3000, data.StoredMeasurements);
        Assert.Equal(Enumerable.Range(1, 1000).Select(i => (long)i), data.Measurements.Select(m => m.Sequence)); // oldest first

        var full = await Archive.LoadAsync(s.Id, 10_000);
        Assert.False(full!.Truncated);
        Assert.Equal(300, full.Measurements.Count(m => m.Outcome == "Timeout" && m.RoundTripMs is null));

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Archive.LoadAsync(s.Id, 10_000, cancelled.Token));
    }

    [Fact]
    public async Task Rename_protect_and_delete_follow_the_rules_and_keep_shared_measurements()
    {
        var shared = Guid.NewGuid();
        var a = await Recorded("A", T0, shared, 20);
        var b = await Recorded("B", T0, shared, 20); // the same physical samples (context, sequence) as A
        var live = await Recorded("Live", T0.AddHours(1), Guid.NewGuid(), 2, end: false);

        Assert.True((await Writer.RenameAsync(a.Id, "  A renamed  ")).Succeeded);
        Assert.False((await Writer.RenameAsync(a.Id, "   ")).Succeeded);
        Assert.False((await Writer.RenameAsync(live.Id, "x")).Succeeded); // a recording session is read-only
        Assert.False((await Writer.DeleteAsync(live.Id)).Succeeded);

        Assert.True((await Writer.SetProtectedAsync(a.Id, true)).Succeeded);
        var protectedDelete = await Writer.DeleteAsync(a.Id);
        Assert.False(protectedDelete.Succeeded);
        Assert.Contains("protected", protectedDelete.Message, StringComparison.Ordinal);
        Assert.True((await Writer.SetProtectedAsync(a.Id, false)).Succeeded);

        var deleted = await Writer.DeleteAsync(a.Id);
        Assert.True(deleted.Succeeded);
        Assert.Contains("stay for the other sessions", deleted.Message, StringComparison.Ordinal);
        var names = (await Archive.ListAsync(new RecordingQuery())).Sessions.Select(s => s.Name).ToArray();
        Assert.DoesNotContain("A renamed", names);
        Assert.Equal(20, (await Archive.LoadAsync(b.Id, 100))!.Measurements.Count); // B keeps its (shared) measurements
    }

    [Fact]
    public async Task An_import_gets_a_new_id_its_own_namespace_and_its_provenance()
    {
        var context = Guid.NewGuid();
        var original = await Recorded("Source", T0, context, 30);
        var data = (await Archive.LoadAsync(original.Id, 100))!;
        var portable = new PortableSession(data.Session, data.Measurements, data.Events, data.Outages, data.Gaps);

        var first = await Writer.ImportAsync(portable, "EVA Pulse test");
        var second = await Writer.ImportAsync(portable, "EVA Pulse test"); // the same file twice: two distinct sessions, no collision
        Assert.True(first.Succeeded && second.Succeeded);
        Assert.NotEqual(original.Id, first.SessionId);
        Assert.NotEqual(first.SessionId, second.SessionId);

        var imported = (await Archive.LoadAsync(first.SessionId!.Value, 100))!;
        Assert.Equal(RecordingOrigin.Imported, imported.Session.Origin);
        Assert.Equal(original.Id, imported.Session.SourceSessionId);
        Assert.Equal("EVA Pulse test", imported.Session.SourceApp);
        Assert.NotNull(imported.Session.ImportedUtc);
        Assert.Equal(RecordingSessionState.Finalized, imported.Session.State); // the source state, not a live session
        Assert.Equal(30, imported.Measurements.Count);
        Assert.All(imported.Measurements, m => Assert.NotEqual(context, m.ContextId)); // never merged with the live samples
        Assert.All(imported.Measurements, m => Assert.StartsWith("imported:", m.Consumer, StringComparison.Ordinal));
        Assert.Equal(data.Measurements.Select(m => (m.SentUtc, m.Outcome, m.RoundTripMs)), imported.Measurements.Select(m => (m.SentUtc, m.Outcome, m.RoundTripMs)));
        Assert.Equal(30, (await Archive.LoadAsync(original.Id, 100))!.Measurements.Count); // the original is untouched
        Assert.Equal(1, (await Archive.ListAsync(new RecordingQuery { Origin = RecordingOrigin.Local })).Total);
        Assert.Equal(2, (await Archive.ListAsync(new RecordingQuery { Origin = RecordingOrigin.Imported })).Total);
    }

    [Fact]
    public async Task A_schema_1_database_is_read_as_is_and_upgraded_only_by_the_writer_with_a_backup()
    {
        Directory.CreateDirectory(_folder);
        var s = Session("Legacy m4", T0);
        using (var v1 = new SqliteRecordingSink(DbPath, SqliteRecordingSink.BuiltInMigrations.Where(m => m.Version == 1).ToArray()))
        {
            v1.Open();
            v1.Write([new RecordingBegin(s), new RecordingEnd(s.Id, T0.AddMinutes(1), "stopped by the user")]);
        }

        SqliteConnection.ClearAllPools();
        var listed = Assert.Single((await Archive.ListAsync(new RecordingQuery())).Sessions);
        Assert.Equal(RecordingOrigin.Local, listed.Origin);
        Assert.False(File.Exists(DbPath + ".v1.bak")); // reading never migrates

        var page = await Writer.ListSessionsAsync(); // the writer opens it: backup, then upgrade
        Assert.Equal("Legacy m4", Assert.Single(page).Name);
        Assert.True(File.Exists(DbPath + ".v1.bak"));
        Assert.True((await Writer.RenameAsync(s.Id, "Legacy m4 (kept)")).Succeeded);
        Assert.Equal("Legacy m4 (kept)", Assert.Single((await Archive.ListAsync(new RecordingQuery())).Sessions).Name);
    }
}
