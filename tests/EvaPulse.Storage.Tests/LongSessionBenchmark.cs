using System.Diagnostics;
using System.Globalization;
using System.Text;
using EvaPulse.Core.Recording;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace EvaPulse.Storage.Tests;

/// <summary>
/// 6.5-m5.1 — reproducible long-session benchmark (separate from routine CI: <c>--filter Category=Benchmark</c>). Writes
/// 8 h (230 400 attempts) and 72 h (2 073 600 attempts) synthetic events at the default 8 attempts/s through the real
/// SQLite sink into temporary databases, then measures and checks: writer (sink) throughput, database / WAL size,
/// overview, whole-session window, windows near the end, cancellation latency, single CSV, complete CSV archive and
/// session-file export (or its refusal), and retention cost. Results are written to the test output and, when
/// <c>EVAPULSE_BENCHMARK_REPORT</c> is set, appended to that file. Timings are observations on the machine that runs it.
/// </summary>
[Trait("Category", "Benchmark")]
public sealed class LongSessionBenchmark(ITestOutputHelper output) : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "evapulse-bench-" + Guid.NewGuid().ToString("N"));
    private readonly StringBuilder _report = new();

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

    [Fact]
    public Task Eight_hours() => Run(TimeSpan.FromHours(8));

    [Fact]
    public Task Seventy_two_hours() => Run(TimeSpan.FromHours(72));

    private void Line(string text)
    {
        output.WriteLine(text);
        _report.AppendLine(text);
    }

    private static string Mb(long bytes) => (bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";

    private static long Size(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

    private async Task<(T Result, TimeSpan Elapsed, long Allocated)> Measure<T>(Func<Task<T>> work)
    {
        GC.Collect();
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var watch = Stopwatch.StartNew();
        var result = await work();
        watch.Stop();
        return (result, watch.Elapsed, GC.GetTotalAllocatedBytes(precise: true) - allocated);
    }

    private string Row(string what, TimeSpan elapsed, long allocated, string detail = "") =>
        string.Create(CultureInfo.InvariantCulture, $"| {what} | {elapsed.TotalMilliseconds:0} ms | {Mb(allocated)} allocated | {detail} |");

    private async Task Run(TimeSpan duration)
    {
        Directory.CreateDirectory(_folder);
        var db = Path.Combine(_folder, SqliteRecordingSink.FileName);
        Line($"## Long-session benchmark — {duration.TotalHours:0} h synthetic event (8 attempts/s), {RuntimeInformationText()}");
        Line("| Step | Time | Managed allocations | Detail |");
        Line("|---|---|---|---|");

        SyntheticRecording data;
        long walBeforeClose;
        var gen = Stopwatch.StartNew();
        using (var sink = new SqliteRecordingSink(db))
        {
            sink.Open();
            data = SyntheticRecording.Write(sink, duration);
            walBeforeClose = Size(db + "-wal");
            // the session is protected while it is measured (the retention audit, unprotected, runs last)
            Assert.True(sink.SetProtected(data.Session.Id, true).Succeeded);
            var retention = Stopwatch.StartNew();
            sink.ApplyRetention(new RecordingRetention(), []);
            Line(Row("Retention check (default 512 MB / 90 d / 500), session protected", retention.Elapsed, 0,
                $"database {Mb(Size(db))}, {(Size(db) > 512L * 1024 * 1024 ? "over" : "within")} budget; {sink.ListSessions().Count} session(s) kept"));
        }

        gen.Stop();
        SqliteConnection.ClearAllPools();
        Line(string.Create(CultureInfo.InvariantCulture,
            $"| Write {data.Measurements:N0} measurements through the sink | {gen.Elapsed.TotalSeconds:0.0} s | — | {data.ItemsPerSecond:N0} items/s; DB {Mb(Size(db))}; WAL before close {Mb(walBeforeClose)}, after close {Mb(Size(db + "-wal"))} |"));

        var archive = new SqliteRecordingArchive(db);
        var id = data.Session.Id;
        var (overview, t1, a1) = await Measure(() => archive.OverviewAsync(id));
        Assert.NotNull(overview);
        Assert.Equal(data.First, overview!.FirstUtc);
        Assert.Equal(data.Last, overview.LastUtc);
        Assert.Equal(data.Measurements, overview.Counts.Measurements);
        Line(Row("Overview (bounds, counts, outages, gaps)", t1, a1, $"{overview.Counts.Measurements:N0} measurements, true end {overview.LastUtc:u}"));

        var (whole, t2, a2) = await Measure(() => archive.WindowAsync(id, new RecordingWindowRequest(overview.Whole)));
        Assert.False(whole!.IsRaw);
        Assert.Equal(data.Measurements, whole.Measurements);
        foreach (var s in whole.Stats)
        {
            var e = data.Expected[s.Probe];
            Assert.Equal(e.Sent, s.Sent);
            Assert.Equal(e.Failed, s.Failed);
            Assert.Equal(e.Max, s.MaxMs);
        }

        Assert.Contains(whole.Reduced, p => p.Value == 1500 && p.AtUtc == data.SpikeUtc);
        Line(Row("Whole-session window (reduced, exact stats incl. p95)", t2, a2, $"{whole.Reduced.Count:N0} points for 1 600 buckets"));

        var lastHour = new RecordingRange(overview.LastUtc - TimeSpan.FromHours(1), overview.LastUtc);
        var (hour, t3, a3) = await Measure(() => archive.WindowAsync(id, new RecordingWindowRequest(lastHour)));
        Assert.Equal(1500, hour!.Stats.Single(s => s.Probe == "Gateway").MaxMs);
        Line(Row("Last hour window", t3, a3, $"{hour.Measurements:N0} measurements, raw: {hour.IsRaw}"));

        var lastMinutes = new RecordingRange(data.SpikeUtc - TimeSpan.FromMinutes(2), data.SpikeUtc + TimeSpan.FromMinutes(1));
        var (minutes, t4, a4) = await Measure(() => archive.WindowAsync(id, new RecordingWindowRequest(lastMinutes)));
        Assert.True(minutes!.IsRaw);
        Assert.Contains(minutes.Raw!, m => m.RoundTripMs == 1500);
        Line(Row("3 min window near the end (raw)", t4, a4, $"{minutes.Measurements:N0} measurements"));

        using (var cts = new CancellationTokenSource())
        {
            var task = archive.WindowAsync(id, new RecordingWindowRequest(overview.Whole), cts.Token);
            await Task.Delay(150);
            var watch = Stopwatch.StartNew();
            await cts.CancelAsync();
            var cancelled = false;
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Line(Row("Cancel a whole-session read 150 ms after it started", watch.Elapsed, 0, cancelled ? "cancelled" : "had already completed"));
        }

        var csvPath = Path.Combine(_folder, "whole.csv");
        var (csvRows, t5, a5) = await Measure(async () =>
        {
            await using var stream = File.Create(csvPath);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(true));
            var csv = new RecordingCsvWriter(writer);
            await archive.ReadAsync(id, null, csv);
            return csv.Rows;
        });
        Assert.Equal(data.Measurements, csvRows);
        Line(Row("Single CSV, whole session (streamed)", t5, a5, $"{csvRows:N0} rows, {Mb(Size(csvPath))}"));

        var zipPath = Path.Combine(_folder, "whole.zip");
        var (zipRows, t6, a6) = await Measure(async () =>
        {
            await using var stream = File.Create(zipPath);
            using var zip = new RecordingCsvArchiveWriter(stream);
            await archive.ReadAsync(id, null, zip);
            return zip.Rows;
        });
        Assert.Equal([data.Measurements, data.Events, 1L, 1L], zipRows);
        Line(Row("Complete CSV archive (ZIP), whole session", t6, a6, $"{Mb(Size(zipPath))}"));

        var estimate = PortableSessionFile.StreamingWriter.Estimate(overview.Counts);
        var filePath = Path.Combine(_folder, "whole.evapulse");
        var (outcome, t7, a7) = await Measure(async () =>
        {
            try
            {
                await using var scratch = new FileStream(filePath + ".data", FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
                using var writer = new PortableSessionFile.StreamingWriter(scratch, "EVA Pulse benchmark", DateTimeOffset.UtcNow);
                await archive.ReadAsync(id, null, writer);
                await using var file = File.Create(filePath);
                writer.Finish(file);
                return $"written {Mb(Size(filePath))}";
            }
            catch (PortableSessionException ex)
            {
                return "refused: " + ex.Message;
            }
        });
        Line(Row(".evapulse export (whole session)", t7, a7, $"estimate {Mb(estimate)} → {outcome}"));
        if (estimate < 100L * 1024 * 1024)
        {
            Assert.StartsWith("written", outcome, StringComparison.Ordinal);
            await using var file = File.OpenRead(filePath);
            Assert.Equal(data.Measurements, PortableSessionFile.Read(file).Measurements.Count);
        }
        else if (estimate > 160L * 1024 * 1024)
        {
            Assert.StartsWith("refused", outcome, StringComparison.Ordinal); // never a cut or partial file
            Assert.False(File.Exists(filePath)); // nothing written
        }

        // Retention audit (reported, not changed in m5.1): what happens at the End of this recording with the defaults when
        // it is not protected — the writer removes the finished session from the active set, then applies retention.
        SqliteConnection.ClearAllPools();
        using (var sink = new SqliteRecordingSink(db))
        {
            sink.Open();
            Assert.True(sink.SetProtected(id, false).Succeeded);
            var before = Size(db);
            var audit = Stopwatch.StartNew();
            sink.ApplyRetention(new RecordingRetention(), []);
            var kept = sink.ListSessions().Any(x => x.Id == id);
            Line(Row("AUDIT — default retention right after End, session not protected", audit.Elapsed, 0,
                kept ? "the finished session is kept" : "the finished session is REMOVED (it alone exceeds 512 MB)"));
            if (before <= 400L * 1024 * 1024)
            {
                Assert.True(kept); // within the budget the finished session stays
            }
        }

        Line(string.Create(CultureInfo.InvariantCulture, $"Process peak working set: {Mb(Process.GetCurrentProcess().PeakWorkingSet64)} (whole test process)."));
        Line(string.Empty);
        if (Environment.GetEnvironmentVariable("EVAPULSE_BENCHMARK_REPORT") is { Length: > 0 } reportPath)
        {
            await File.AppendAllTextAsync(reportPath, _report.ToString());
        }
    }

    private static string RuntimeInformationText() =>
        $"{System.Runtime.InteropServices.RuntimeInformation.OSDescription.Trim()}, {Environment.ProcessorCount} logical CPUs, {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}";
}
