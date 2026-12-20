using System.IO.Compression;
using System.Text;

namespace EvaPulse.Core.Recording;

/// <summary>
/// 6.5-m5.1 — the standard CSV export: <b>one</b> file with the measurements of the session or of a range (send order,
/// UTC, rtt in ms — empty when there was no answer, never 0; pre-roll and context ids kept). Events, outages and gaps
/// are not turned into sample rows: they are in the complete archive (<see cref="RecordingCsvArchiveWriter"/>).
/// Streaming: one row at a time.
/// </summary>
public sealed class RecordingCsvWriter : IRecordedSessionVisitor
{
    private readonly TextWriter _writer;

    public RecordingCsvWriter(TextWriter writer) => _writer = writer ?? throw new ArgumentNullException(nameof(writer));

    public long Rows { get; private set; }

    public void Begin(RecordingSessionInfo session, RecordedCounts counts, RecordingRange? range) => _writer.Write(RecordingCsv.MeasurementsHeader + "\r\n");

    public void Measurement(RecordedMeasurement measurement)
    {
        RecordingCsv.Write(_writer, measurement);
        Rows++;
    }

    public void Event(RecordedEvent recordedEvent)
    {
    }

    public void Outage(RecordedOutage outage)
    {
    }

    public void Gap(RecordingGap gap)
    {
    }

    public void End() => _writer.Flush();
}

/// <summary>
/// 6.5-m5.1 — the complete CSV archive: <b>one</b> ZIP file holding four related CSV files of one session (or one
/// range): <c>measurements.csv</c>, <c>events.csv</c>, <c>outages.csv</c>, <c>gaps.csv</c> — each with its header, also
/// when empty. Same format as the single CSV (RFC 4180, UTF-8 with BOM, invariant numbers, UTC ISO 8601, formula guard).
/// With a range: measurements and events inside it; outage rows and gaps that meet it, whole as stored (a row is never
/// clipped, merged or repaired). Streaming: each entry is written row by row (bounded memory).
/// </summary>
public sealed class RecordingCsvArchiveWriter : IRecordedSessionVisitor, IDisposable
{
    public static readonly IReadOnlyList<string> EntryNames = ["measurements.csv", "events.csv", "outages.csv", "gaps.csv"];

    private readonly ZipArchive _zip;
    private StreamWriter? _entry;
    private int _section = -1;

    /// <param name="output">Destination stream (left open).</param>
    public RecordingCsvArchiveWriter(Stream output)
    {
        ArgumentNullException.ThrowIfNull(output);
        _zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
    }

    public long[] Rows { get; } = new long[4];

    public void Begin(RecordingSessionInfo session, RecordedCounts counts, RecordingRange? range) => Advance(0);

    public void Measurement(RecordedMeasurement measurement)
    {
        Advance(0);
        RecordingCsv.Write(_entry!, measurement);
        Rows[0]++;
    }

    public void Event(RecordedEvent recordedEvent)
    {
        Advance(1);
        RecordingCsv.Write(_entry!, recordedEvent);
        Rows[1]++;
    }

    public void Outage(RecordedOutage outage)
    {
        Advance(2);
        RecordingCsv.Write(_entry!, outage);
        Rows[2]++;
    }

    public void Gap(RecordingGap gap)
    {
        Advance(3);
        RecordingCsv.Write(_entry!, gap);
        Rows[3]++;
    }

    public void End()
    {
        Advance(3);
        _entry?.Dispose();
        _entry = null;
        _section = 4;
        _zip.Dispose(); // writes the central directory
    }

    public void Dispose()
    {
        _entry?.Dispose();
        _zip.Dispose();
    }

    private void Advance(int section)
    {
        if (_section > section)
        {
            throw new InvalidOperationException("Session items must come in order: measurements, events, outages, gaps.");
        }

        while (_section < section)
        {
            _entry?.Dispose();
            _section++;
            var entry = _zip.CreateEntry(EntryNames[_section], CompressionLevel.Optimal);
            entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero); // no local clock leaks into the archive
            _entry = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            _entry.Write(_section switch
            {
                0 => RecordingCsv.MeasurementsHeader,
                1 => RecordingCsv.EventsHeader,
                2 => RecordingCsv.OutagesHeader,
                _ => RecordingCsv.GapsHeader,
            } + "\r\n");
        }
    }
}
