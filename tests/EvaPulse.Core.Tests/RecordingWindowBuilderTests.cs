using System.IO.Compression;
using System.Text;
using EvaPulse.Core.Models;
using EvaPulse.Core.Recording;

namespace EvaPulse.Core.Tests;

/// <summary>
/// 6.5-m5.1 — reduction of long recorded windows (pure): the real extremes, every measured failure (counted), local
/// errors, context changes and holes survive; statistics are exact over every measurement (compared with a direct
/// computation), never over the reduction or the first N rows; streaming exports (session file, single CSV, CSV archive).
/// Synthetic documentation addresses only.
/// </summary>
public sealed class RecordingWindowBuilderTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 19, 22, 0, 0, TimeSpan.Zero);
    private static readonly Guid Session = Guid.NewGuid();

    private static RecordedMeasurement M(string probe, Guid context, long seq, DateTimeOffset at, string outcome = "Success", double? rtt = 5) =>
        new(Session, "pulsator:a:" + probe.ToLowerInvariant(), probe, context, seq, at, "192.0.2.1", "ICMP", outcome, outcome == "Success" ? rtt : null);

    /// <summary>3 h of a 200 ms gateway probe: a 900 ms spike near the end, a 30 s hole, a context change, 1 failure every 1000.</summary>
    private static List<RecordedMeasurement> Long(out Guid c1, out Guid c2)
    {
        c1 = Guid.NewGuid();
        c2 = Guid.NewGuid();
        var rows = new List<RecordedMeasurement>();
        var n = 3 * 3600 * 5;
        for (var i = 0; i < n; i++)
        {
            var at = T0.AddMilliseconds(200.0 * i);
            if (i is >= 20_000 and < 20_150)
            {
                continue; // a 30 s hole (no sample: an outage or a pause)
            }

            var context = i < 30_000 ? c1 : c2;
            var outcome = i % 1000 == 999 ? "Timeout" : i == 40_000 ? "LocalError" : "Success";
            var rtt = i == n - 50 ? 900 : 4 + (i % 7);
            rows.Add(M("Gateway", context, i + 1, at, outcome, rtt));
        }

        return rows;
    }

    private static RecordedWindow Build(IEnumerable<RecordedMeasurement> rows, RecordingRange range, int buckets = 400, int raw = 1000)
    {
        var builder = new RecordingWindowBuilder(new RecordingWindowRequest(range, buckets, raw));
        foreach (var row in rows)
        {
            builder.Add(row);
        }

        return builder.Build([], 0);
    }

    [Fact]
    public void A_reduced_window_keeps_extremes_failures_holes_and_context_changes()
    {
        var rows = Long(out _, out var c2);
        var window = Build(rows, new RecordingRange(T0, rows[^1].SentUtc));
        Assert.False(window.IsRaw);
        Assert.Equal(rows.Count, window.Measurements); // every stored measurement counted, not the first N
        Assert.InRange(window.Reduced.Count, 400, 400 * 12);

        var spike = rows.Single(r => r.RoundTripMs == 900).SentUtc;
        Assert.Contains(window.Reduced, p => p.Kind == ReducedPointKind.Latency && p.Value == 900 && p.AtUtc == spike); // the late spike, at its real time
        Assert.Equal(rows.Count(r => r.Outcome == "Timeout"), window.Reduced.Where(p => p.Kind == ReducedPointKind.Failure).Sum(p => p.Count)); // every failure counted
        Assert.Equal(1, window.Reduced.Where(p => p.Kind == ReducedPointKind.LocalError).Sum(p => p.Count));
        Assert.Contains(window.Reduced, p => p.BreakBefore && p.ContextId == c2); // context change: no line across
        var afterHole = rows.First(r => r.Sequence > 20_150).SentUtc;
        Assert.Contains(window.Reduced, p => p.BreakBefore && p.AtUtc >= afterHole && p.AtUtc < afterHole.AddSeconds(30)); // the hole breaks the line
        Assert.All(window.Reduced.Where(p => p.Kind is ReducedPointKind.Latency), p => Assert.NotNull(p.Value));
        Assert.DoesNotContain(window.Reduced, p => p.Kind == ReducedPointKind.Latency && p.Value == 0); // never 0 ms for a failure
    }

    [Fact]
    public void Statistics_are_exact_over_every_measurement_not_the_reduction()
    {
        var rows = Long(out _, out _);
        var window = Build(rows, new RecordingRange(T0, rows[^1].SentUtc));
        var stats = Assert.Single(window.Stats);

        var answered = rows.Where(r => r.Outcome == "Success").ToArray();
        var rtts = answered.Select(r => r.RoundTripMs!.Value).Order().ToArray();
        var jitter = new List<double>();
        for (var i = 1; i < answered.Length; i++)
        {
            if (answered[i].ContextId == answered[i - 1].ContextId)
            {
                jitter.Add(Math.Abs(answered[i].RoundTripMs!.Value - answered[i - 1].RoundTripMs!.Value));
            }
        }

        Assert.Equal(rows.Count, stats.Sent);
        Assert.Equal(answered.Length, stats.Answered);
        Assert.Equal(rows.Count(r => r.Outcome == "Timeout"), stats.Failed);
        Assert.Equal(1, stats.LocalErrors);
        Assert.Equal(rtts[0], stats.MinMs);
        Assert.Equal(900, stats.MaxMs);
        Assert.Equal(rtts.Average(), stats.AvgMs!.Value, 9);
        Assert.Equal(rtts[(int)Math.Ceiling(0.95 * rtts.Length) - 1], stats.P95Ms);
        Assert.Equal(jitter.Average(), stats.JitterMs!.Value, 9);
        Assert.Equal(100.0 * stats.Failed / (stats.Answered + stats.Failed), stats.LossPercent!.Value, 12);
    }

    [Fact]
    public void A_late_window_is_raw_and_holds_exactly_its_measurements()
    {
        var rows = Long(out _, out _);
        var range = new RecordingRange(rows[^600].SentUtc, rows[^1].SentUtc);
        var window = Build(rows, range, raw: 1000);
        Assert.True(window.IsRaw);
        Assert.Equal(600, window.Measurements);
        Assert.Equal(rows.TakeLast(600).Select(r => r.Sequence), window.Raw!.Select(r => r.Sequence));
        Assert.Equal(900, window.Stats[0].MaxMs);
        Assert.Empty(window.Reduced);
    }

    [Fact]
    public void Stats_order_and_percentile_rank_are_stable()
    {
        Assert.Equal(["Gateway", "Upstream", "Internet", "Custom"], RecordingWindowBuilder.Order(["Custom", "Internet", "Gateway", "Upstream"]));
        Assert.Equal(-1, RecordingWindowBuilder.Percentile95Index(0));
        Assert.Equal(0, RecordingWindowBuilder.Percentile95Index(1));
        Assert.Equal(94, RecordingWindowBuilder.Percentile95Index(100));
        Assert.Equal(ProbeOutcome.LocalError, RecordingWindowBuilder.Outcome("7")); // a numeric outcome is never trusted as a name
    }

    // ----- streaming exports --------------------------------------------------------------------------------------

    private static RecordingSessionInfo Info(RecordingSessionState state = RecordingSessionState.Finalized) => new()
    {
        Id = Session, Name = "Hall A — =cmd", ModuleKind = "pulsator", ModuleInstanceId = Guid.NewGuid(), StartUtc = T0, EndUtc = T0.AddHours(1), State = state,
        InterfaceName = "Ethernet",
    };

    private static void Feed(IRecordedSessionVisitor visitor, RecordingSessionInfo info, IReadOnlyList<RecordedMeasurement> rows, int events = 2, int outages = 1, int gaps = 1)
    {
        visitor.Begin(info, new RecordedCounts(rows.Count, events, outages, gaps), null);
        foreach (var row in rows)
        {
            visitor.Measurement(row);
        }

        for (var i = 0; i < events; i++)
        {
            visitor.Event(new RecordedEvent(Session, T0.AddSeconds(i), "Failure", "Gateway: no answer", "Gateway", "192.0.2.1 · Timeout", "measured", "Ethernet", "ICMP", 1));
        }

        for (var i = 0; i < outages; i++)
        {
            visitor.Outage(new RecordedOutage(Session, T0.AddMinutes(i + 1), T0.AddMinutes(i + 1).AddSeconds(8), "LinkDown", "Restored", null, true, "Ethernet", "Windows interface data"));
        }

        for (var i = 0; i < gaps; i++)
        {
            visitor.Gap(new RecordingGap(Session, T0.AddMinutes(30), T0.AddMinutes(30).AddSeconds(2), 12, "queue full"));
        }

        visitor.End();
    }

    [Fact]
    public void The_streamed_session_file_is_read_back_identically()
    {
        var rows = Long(out _, out _).Take(5000).ToList();
        using var scratch = new MemoryStream();
        using var writer = new PortableSessionFile.StreamingWriter(scratch, "EVA Pulse test", T0.AddDays(1));
        Feed(writer, Info(), rows);
        using var file = new MemoryStream();
        writer.Finish(file);
        file.Position = 0;
        var read = PortableSessionFile.Read(file);
        Assert.Equal(rows.Count, read.Measurements.Count);
        Assert.Equal(rows.Select(r => (r.SentUtc, r.Outcome, r.RoundTripMs, r.Sequence)), read.Measurements.Select(r => (r.SentUtc, r.Outcome, r.RoundTripMs, r.Sequence)));
        Assert.Equal(2, read.Events.Count);
        Assert.Single(read.Outages);
        Assert.Single(read.Gaps);
        Assert.Equal(Info().Name, read.Session.Name);
    }

    [Fact]
    public void A_session_too_large_for_a_file_is_refused_and_never_cut()
    {
        var rows = Long(out _, out _).Take(20_000).ToList();
        using var scratch = new MemoryStream();
        var limits = new PortableSessionFile.Limits { MaxBytes = 1024 * 1024, MaxManifestBytes = 16 * 1024 };
        using var writer = new PortableSessionFile.StreamingWriter(scratch, "EVA Pulse test", T0, limits);
        var refused = Assert.Throws<PortableSessionException>(() => Feed(writer, Info(), rows));
        Assert.Contains("Complete CSV archive", refused.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => writer.Finish(new MemoryStream())); // nothing can be finished from a partial read

        using var counted = new PortableSessionFile.StreamingWriter(new MemoryStream(), "EVA Pulse test", T0, new PortableSessionFile.Limits { MaxMeasurements = 10 });
        Assert.Throws<PortableSessionException>(() => counted.Begin(Info(), new RecordedCounts(11, 0, 0, 0), null)); // refused before anything is written
        using var live = new PortableSessionFile.StreamingWriter(new MemoryStream(), "EVA Pulse test", T0);
        Assert.Throws<PortableSessionException>(() => live.Begin(Info(RecordingSessionState.Recording), new RecordedCounts(0, 0, 0, 0), null));
        Assert.True(PortableSessionFile.StreamingWriter.Estimate(new RecordedCounts(230_400, 0, 0, 0)) < 128L * 1024 * 1024); // 8 h at the default rate fits
        Assert.True(PortableSessionFile.StreamingWriter.Estimate(new RecordedCounts(691_200, 0, 0, 0)) > 128L * 1024 * 1024); // 24 h does not
    }

    [Fact]
    public void The_single_csv_holds_measurements_only_and_the_archive_holds_four_files()
    {
        var rows = Long(out _, out _).Take(1200).ToList(); // includes a measured failure (attempt 1000)
        var text = new StringWriter();
        var single = new RecordingCsvWriter(text);
        Feed(single, Info(), rows);
        var lines = text.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(RecordingCsv.MeasurementsHeader, lines[0]);
        Assert.Equal(1200, lines.Length - 1); // no event / outage rows disguised as samples
        Assert.Equal(1200, single.Rows);
        Assert.Contains(lines, l => l.Contains(",Timeout,,", StringComparison.Ordinal)); // unanswered: empty rtt, never 0

        using var zipped = new MemoryStream();
        using (var archive = new RecordingCsvArchiveWriter(zipped))
        {
            Feed(archive, Info(), rows, events: 0, outages: 2, gaps: 0);
            Assert.Equal([1200L, 0L, 2L, 0L], archive.Rows);
        }

        zipped.Position = 0;
        using var zip = new ZipArchive(zipped, ZipArchiveMode.Read);
        Assert.Equal(RecordingCsvArchiveWriter.EntryNames, zip.Entries.Select(e => e.FullName));
        string Entry(string name)
        {
            using var reader = new StreamReader(zip.GetEntry(name)!.Open(), Encoding.UTF8);
            return reader.ReadToEnd();
        }

        Assert.Equal(1201, Entry("measurements.csv").Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal(RecordingCsv.EventsHeader + "\r\n", Entry("events.csv")); // header-only when empty
        Assert.Equal(3, Entry("outages.csv").Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal(RecordingCsv.GapsHeader + "\r\n", Entry("gaps.csv"));
    }
}
