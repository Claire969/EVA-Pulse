using EvaPulse.Core.Recording;
using EvaPulse.Presentation.Chart;
using EvaPulse.Presentation.Sessions;
using EvaPulse.Storage;
using Microsoft.Data.Sqlite;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// 6.5-m5 — Session Manager and offline review on real temporary SQLite databases with synthetic sessions: nothing is
/// created or sent by opening it; reviews span the whole session (beyond the 15 min live memory) with honest figures
/// (outages, pauses, gaps and local errors are not loss; no RTT invented); legacy m4 rows are flagged, never repaired;
/// export / import round trip, refused files add nothing, CSV and destructive actions follow the rules.
/// </summary>
public sealed class SessionManagerTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "evapulse-sm-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingWriter _writer;
    private readonly List<string> _confirmations = [];
    private string? _savePath;
    private string? _openPath;
    private bool _confirm = true;

    public SessionManagerTests()
    {
        _writer = new RecordingWriter(() => new SqliteRecordingSink(DbPath));
    }

    private string DbPath => Path.Combine(_folder, "db", SqliteRecordingSink.FileName);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _writer.ShutdownAsync(TimeSpan.FromSeconds(5));
        _writer.Dispose();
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

    private SessionManagerViewModel Manager(SessionReviewOptions? review = null) => new(new SessionManagerServices
    {
        Review = review ?? new SessionReviewOptions(),
        Archive = new SqliteRecordingArchive(DbPath),
        Maintenance = _writer,
        SaveFile = (_, _, _) => _savePath,
        OpenFile = (_, _) => _openPath,
        Confirm = message => { _confirmations.Add(message); return _confirm; },
        AppName = "EVA Pulse test",
        Zone = TimeZoneInfo.Utc,
    });

    /// <summary>A 40-minute synthetic session: 1 s probes, a context change, a spike, an outage with no samples, a writer gap,
    /// local errors, and (optionally) legacy m4 outage rows.</summary>
    private async Task<RecordingSessionInfo> Seed(string name = "Hall A — show", bool legacy = false, RecordingSessionState end = RecordingSessionState.Finalized)
    {
        var s = new RecordingSessionInfo
        {
            Id = Guid.NewGuid(), Name = name, ModuleKind = "pulsator", ModuleInstanceId = Guid.NewGuid(), StartUtc = T0, InterfaceName = "Ethernet",
            Context = "Gateway ICMP 192.0.2.1 every 1 s; Internet ICMP 203.0.113.10 every 1 s",
        };
        _writer.Begin(s);
        var c1 = Guid.NewGuid();
        var c2 = Guid.NewGuid();
        for (var i = 1; i <= 2400; i++)
        {
            var at = T0.AddSeconds(i);
            if (i is > 600 and < 620)
            {
                continue; // the outage: nothing measured
            }

            var context = i < 1200 ? c1 : c2;
            var outcome = i == 900 ? "Timeout" : i == 950 ? "LocalError" : "Success";
            double? rtt = outcome == "Success" ? (i == 1000 ? 850 : 5 + (i % 4)) : null;
            _writer.Enqueue(new RecordedMeasurement(s.Id, "pulsator:a:gateway", "Gateway", context, i, at, "192.0.2.1", "ICMP", outcome, rtt));
            _writer.Enqueue(new RecordedMeasurement(s.Id, "pulsator:a:internet", "Internet", context, 10_000 + i, at,
                "203.0.113.10", "ICMP", "Success", 12));
        }

        _writer.Enqueue(new RecordedEvent(s.Id, T0.AddSeconds(900), "Failure", "Gateway: no answer", "Gateway", "192.0.2.1 · Timeout", "measured ICMP echo", "Ethernet", "ICMP"));
        _writer.Enqueue(new RecordedEvent(s.Id, T0.AddSeconds(901), "Recovery", "Gateway: answering again", "Gateway", "after 1 failed attempt", "measured ICMP echo", "Ethernet", "ICMP", 1));
        _writer.Enqueue(new RecordedOutage(s.Id, T0.AddSeconds(600), T0.AddSeconds(620), "LinkDown", "Restored", null, true, "Ethernet", "Windows interface data"));
        if (legacy)
        {
            _writer.Enqueue(new RecordedOutage(s.Id, T0.AddSeconds(600).AddTicks(373), null, "LinkDown", "Open", null, true, "Ethernet", "Windows interface data"));
        }

        if (end == RecordingSessionState.Finalized)
        {
            _writer.End(s.Id, T0.AddSeconds(2401), "stopped by the user");
        }

        Assert.True(await _writer.FlushAsync(TimeSpan.FromSeconds(20)));
        if (legacy)
        {
            // what m4 left behind: an Open duplicate in a finalized session (the m4.1 sink would close it at End)
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE outage SET end_kind = 'Open', end_utc = NULL, end_reason = NULL WHERE start_utc LIKE '%.0000373Z';";
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }

        return s;
    }

    private static async Task<SessionReviewViewModel> Select(SessionManagerViewModel manager, Guid id)
    {
        await manager.LoadAsync();
        manager.Selected = manager.Sessions.Single(s => s.Id == id);
        // m5.1: the review reads its first (whole-session) window asynchronously
        for (var i = 0; i < 500 && (manager.Review is null || (manager.Review.LoadedWindow is null && manager.Review.LoadError is null)); i++)
        {
            await Task.Delay(20);
        }

        var review = manager.Review ?? throw new InvalidOperationException(manager.Status);
        await review.CurrentLoad;
        return review;
    }

    [Fact]
    public async Task Opening_the_manager_without_recordings_creates_and_sends_nothing()
    {
        var manager = Manager();
        await manager.LoadAsync();
        Assert.Empty(manager.Sessions);
        Assert.StartsWith("No recordings yet", manager.EmptyText, StringComparison.Ordinal);
        Assert.False(manager.DeleteCommand.CanExecute(null));
        Assert.False(File.Exists(DbPath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(DbPath)));
    }

    [Fact]
    public async Task A_long_session_is_reviewed_whole_with_honest_figures()
    {
        var s = await Seed();
        var review = await Select(Manager(), s.Id);
        Assert.True(review.Duration >= TimeSpan.FromMinutes(40)); // beyond the 15 min live memory
        Assert.Equal(review.Duration, review.Window);
        Assert.StartsWith("Whole session", review.RangeText, StringComparison.Ordinal); // m5.1 wording: "Whole session · <from> → <to>"
        Assert.True(review.LoadedWindow!.IsRaw); // 4 762 measurements: every attempt drawn
        Assert.True(review.Gateway.Count > 2300);

        var gateway = review.Stats.Single(x => x.Probe == "Gateway");
        Assert.Equal(1, gateway.Failed); // the Timeout only: the outage, the local error and missing data are not loss
        Assert.Equal(1, gateway.LocalErrors);
        Assert.Equal(850, gateway.MaxMs); // the spike is kept
        Assert.InRange(gateway.LossPercent!.Value, 0.03, 0.05);
        Assert.Equal(2400 - 19, gateway.Sent);

        review.SetWindow(TimeSpan.FromSeconds(580), TimeSpan.FromSeconds(640)); // around the outage
        await review.CurrentLoad; // m5.1: the window is read from the archive
        var during = review.Stats.Single(x => x.Probe == "Gateway");
        Assert.Equal(0, during.Failed); // 19 s without a sample is not 19 failures
        Assert.Single(review.Outages.All());
        review.ZoomOutCommand.Execute(null);
        Assert.True(review.Window > TimeSpan.FromSeconds(60));
        review.FullRangeCommand.Execute(null);
        Assert.Equal(review.Duration, review.Window);
        Assert.Contains(review.IncidentLines, l => l.StartsWith("Outage LinkDown", StringComparison.Ordinal) && l.Contains("Restored", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_wide_window_is_reduced_honestly_and_zooming_in_reaches_single_attempts()
    {
        var s = await Seed();
        var review = await Select(Manager(new SessionReviewOptions { RawLimit = 1000, Buckets = 200 }), s.Id);
        var whole = review.LoadedWindow!;
        Assert.False(whole.IsRaw); // 4 762 measurements > 1 000: reduced
        Assert.Equal(4762, whole.Measurements);
        Assert.True(review.Gateway.PreDerived);
        Assert.InRange(review.Gateway.Count, 10, 200 * 8);
        Assert.Contains("buckets", review.DetailText, StringComparison.Ordinal);

        // figures are exact (same as the raw review of the same session), never computed from the drawn points
        var gateway = review.Stats.Single(x => x.Probe == "Gateway");
        Assert.Equal(2381, gateway.Sent);
        Assert.Equal(1, gateway.Failed);
        Assert.Equal(1, gateway.LocalErrors);
        Assert.Equal(850, gateway.MaxMs);

        // the chart keeps the spike and counts every failure (weighted marks), without a line across the outage
        var drawn = ChartDecimator.Decimate(review.Gateway.Since(TimeSpan.Zero), TimeSpan.Zero, review.Duration, 400, review.GatewayInterval);
        Assert.Equal(850, drawn.MaximumMs);
        Assert.Equal(1, drawn.Markers.Where(m => m.Kind == ChartMarkerKind.Loss).Sum(m => m.Count));
        var after = (int)(620.0 / review.Duration.TotalSeconds * 400); // first column after the 19 s without samples
        Assert.Contains(drawn.Columns, c => Math.Abs(c.X - after) <= 1 && !c.ConnectToPrevious);

        review.Metric = ChartMetric.Loss;
        Assert.True(review.Gateway.PreDerived);
        Assert.InRange(review.Gateway.Since(TimeSpan.Zero).Where(p => p.Kind == ChartPointKind.Success).Max(p => p.RttMs!.Value), 9, 11); // 1 failure in its 10 s window

        review.SetWindow(TimeSpan.FromSeconds(880), TimeSpan.FromSeconds(940));
        await review.CurrentLoad;
        Assert.True(review.LoadedWindow!.IsRaw); // zoomed in: every attempt
        Assert.False(review.Gateway.PreDerived);
        review.FullRangeCommand.Execute(null);
        Assert.Same(whole, review.LoadedWindow); // the whole session is read once
    }

    [Fact]
    public async Task Legacy_open_rows_are_flagged_and_never_repaired()
    {
        var s = await Seed("Legacy m4", legacy: true);
        var review = await Select(Manager(), s.Id);
        Assert.Equal(2, review.Flags.Count);
        Assert.Contains(review.Flags, f => f is not null && f.Contains("legacy m4 row", StringComparison.Ordinal));
        Assert.All(review.Flags, f => Assert.Contains("within 2 ms", f, StringComparison.Ordinal));
        var open = review.Outages.All().Single(o => o.EndReason is not null && o.EndReason.Contains("legacy", StringComparison.Ordinal));
        Assert.Equal(OutageEnd.ObservationEnded, open.EndKind); // drawn as "end not observed" — never as a recovery
        Assert.Equal(2, (await new SqliteRecordingArchive(DbPath).LoadAsync(s.Id, 10))!.Outages.Count); // nothing merged or deleted
    }

    [Fact]
    public async Task Export_and_import_round_trip_and_a_bad_file_adds_nothing()
    {
        var s = await Seed();
        var manager = Manager();
        await Select(manager, s.Id);
        _savePath = Path.Combine(_folder, "out", "hall-a" + PortableSessionFile.Extension);
        Directory.CreateDirectory(Path.GetDirectoryName(_savePath)!);
        await manager.ExportSessionCommand.ExecuteAsync();
        Assert.True(File.Exists(_savePath), manager.Status);
        Assert.Contains("share it with care", manager.Status, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(_savePath)!, "*.tmp-*")); // atomic: no leftover

        _openPath = _savePath;
        await manager.ImportCommand.ExecuteAsync();
        Assert.Equal(2, manager.Sessions.Count);
        var imported = manager.Sessions.Single(x => x.Info.IsImported);
        Assert.Equal(manager.Selected, imported);
        Assert.Contains("imported", imported.StateText, StringComparison.Ordinal);

        var broken = Path.Combine(_folder, "out", "broken" + PortableSessionFile.Extension);
        var bytes = File.ReadAllBytes(_savePath);
        File.WriteAllBytes(broken, bytes[..(bytes.Length / 2)]);
        _openPath = broken;
        await manager.ImportCommand.ExecuteAsync();
        Assert.StartsWith("Import refused, nothing was added", manager.Status, StringComparison.Ordinal);
        Assert.Equal(2, (await new SqliteRecordingArchive(DbPath).ListAsync(new RecordingQuery())).Total);
    }

    [Fact]
    public async Task Csv_exports_one_file_or_one_archive_and_destructive_actions_ask_first()
    {
        // m5.1 (Kura): CSV… writes ONE measurements file; the four tables go into ONE ZIP ("Complete CSV archive…"). The
        // m5 "Replace these files?" confirmation of the four loose files is gone: one destination, asked by the save dialog.
        var s = await Seed();
        var manager = Manager();
        var review = await Select(manager, s.Id);
        review.SetWindow(TimeSpan.FromSeconds(500), TimeSpan.FromSeconds(700));
        await review.CurrentLoad;
        var folder = Path.Combine(_folder, "csv");
        Directory.CreateDirectory(folder);
        _savePath = Path.Combine(folder, "hall.csv");
        await manager.ExportCsvCommand.ExecuteAsync();
        Assert.Equal(["hall.csv"], Directory.GetFiles(folder).Select(Path.GetFileName)); // one file, no leftovers
        var rows = File.ReadAllLines(_savePath);
        Assert.Equal(RecordingCsv.MeasurementsHeader, rows[0].TrimStart('\uFEFF'));
        Assert.InRange(rows.Length - 1, 300, 400); // the visible window only (~181 s × 2 probes)
        Assert.Contains("visible window", manager.Status, StringComparison.Ordinal);

        manager.CsvWindowOnly = false;
        await manager.ExportCsvCommand.ExecuteAsync(); // replaces the file atomically
        Assert.Equal(2 * 2381 + 1, File.ReadAllLines(_savePath).Length); // the whole session: every measurement of both probes

        _savePath = Path.Combine(folder, "hall.zip");
        manager.CsvWindowOnly = true;
        await manager.ExportCsvArchiveCommand.ExecuteAsync();
        using (var zip = System.IO.Compression.ZipFile.OpenRead(_savePath))
        {
            Assert.Equal(RecordingCsvArchiveWriter.EntryNames, zip.Entries.Select(e => e.FullName));
            using var outages = new StreamReader(zip.GetEntry("outages.csv")!.Open());
            Assert.Equal(2, outages.ReadToEnd().Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length); // header + the outage meeting the window
        }

        Assert.Equal(["hall.csv", "hall.zip"], Directory.GetFiles(folder).Select(Path.GetFileName).Order());
        Assert.Empty(_confirmations);

        await manager.ProtectCommand.ExecuteAsync();
        Assert.False(manager.DeleteCommand.CanExecute(null)); // protected: no delete
        await manager.UnprotectCommand.ExecuteAsync();
        _confirm = false;
        await manager.DeleteCommand.ExecuteAsync();
        Assert.Single(manager.Sessions); // declined: kept
        _confirm = true;
        await manager.DeleteCommand.ExecuteAsync();
        Assert.Empty(manager.Sessions);
        Assert.Null(manager.Selected);
    }

    [Fact]
    public async Task A_session_still_recording_is_reviewed_read_only()
    {
        var s = await Seed("Live", end: RecordingSessionState.Recording);
        var manager = Manager();
        var review = await Select(manager, s.Id);
        Assert.Contains("read-only snapshot", review.Summary, StringComparison.Ordinal);
        Assert.False(manager.DeleteCommand.CanExecute(null));
        Assert.False(manager.RenameCommand.CanExecute(null));
        Assert.False(manager.ExportSessionCommand.CanExecute(null));
        Assert.True(manager.ExportCsvCommand.CanExecute(null)); // a CSV of the snapshot is allowed (labelled by its range)
    }

    [Fact]
    public void File_names_are_safe()
    {
        Assert.Equal("Hall A_ show_", SessionManagerViewModel.FileName("Hall A: show?"));
        Assert.Equal("session", SessionManagerViewModel.FileName(".."));
        Assert.DoesNotContain("\\", SessionManagerViewModel.FileName("..\\..\\evil"), StringComparison.Ordinal);
    }
}
