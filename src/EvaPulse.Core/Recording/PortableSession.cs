using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EvaPulse.Core.Models;

namespace EvaPulse.Core.Recording;

/// <summary>One recorded session as carried by a portable <c>.evapulse</c> file (no other session, no setting, no secret).</summary>
public sealed record PortableSession(RecordingSessionInfo Session, IReadOnlyList<RecordedMeasurement> Measurements, IReadOnlyList<RecordedEvent> Events,
    IReadOnlyList<RecordedOutage> Outages, IReadOnlyList<RecordingGap> Gaps);

/// <summary>A refused portable file (the message is shown to the user; nothing was imported).</summary>
public sealed class PortableSessionException : Exception
{
    public PortableSessionException()
    {
    }

    public PortableSessionException(string message) : base(message)
    {
    }

    public PortableSessionException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// 6.5-m5 — the portable session file, version 1. Plain UTF-8 text, two lines:
/// <list type="number">
/// <item>the <b>manifest</b> (JSON object): <c>format</c> = "evapulse-session", <c>version</c> = 1, <c>exportedUtc</c>,
/// <c>app</c>, <c>sessionId</c>, the four item counts, <c>dataBytes</c> and <c>dataSha256</c> (hex SHA-256 of line 2's
/// exact bytes);</item>
/// <item>the <b>data</b> (JSON object): <c>session</c>, <c>measurements</c>, <c>events</c>, <c>outages</c>, <c>gaps</c>.</item>
/// </list>
/// Times are UTC ISO 8601 ("yyyy-MM-ddTHH:mm:ss.fffffffZ"); round-trip times in milliseconds, present only for answered
/// attempts; outcome names are EVA Pulse probe outcomes. Reading validates everything before anything is used: size and
/// count limits, manifest, checksum, types, identities, times, outcomes, text lengths — any problem refuses the whole
/// file. The SHA-256 detects corruption and truncation; it is not a signature (anyone can produce a valid file).
/// </summary>
public static class PortableSessionFile
{
    public const string Format = "evapulse-session";
    public const int Version = 1;
    public const string Extension = ".evapulse";

    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 8,
        NumberHandling = JsonNumberHandling.Strict,
    };

    /// <summary>Import limits (documented defaults).</summary>
    public sealed record Limits
    {
        public long MaxBytes { get; init; } = 128L * 1024 * 1024;
        public int MaxMeasurements { get; init; } = 2_000_000;
        public int MaxEvents { get; init; } = 200_000;
        public int MaxOutages { get; init; } = 50_000;
        public int MaxGaps { get; init; } = 50_000;
        public int MaxText { get; init; } = 4_096;
        public int MaxManifestBytes { get; init; } = 16 * 1024;
    }

    public static string Time(DateTimeOffset value) => value.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

    /// <summary>Writes the session (data line first to a buffer, then manifest + data). The caller handles the destination file.</summary>
    public static void Write(Stream output, PortableSession session, string app, DateTimeOffset exportedUtc)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(session);
        if (session.Session.State == RecordingSessionState.Recording)
        {
            throw new PortableSessionException("A session that is still recording cannot be exported. Stop the recording first.");
        }

        var data = JsonSerializer.SerializeToUtf8Bytes(ToDto(session), Json);
        var manifest = new ManifestDto
        {
            Format = Format,
            Version = Version,
            ExportedUtc = Time(exportedUtc),
            App = app,
            SessionId = session.Session.Id.ToString("D"),
            Measurements = session.Measurements.Count,
            Events = session.Events.Count,
            Outages = session.Outages.Count,
            Gaps = session.Gaps.Count,
            DataBytes = data.Length,
            DataSha256 = Convert.ToHexStringLower(SHA256.HashData(data)),
        };
        output.Write(JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
        output.WriteByte((byte)'\n');
        output.Write(data);
    }

    /// <summary>Reads and fully validates a file. Throws <see cref="PortableSessionException"/> on any problem.</summary>
    public static PortableSession Read(Stream input, Limits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        limits ??= new Limits();
        if (input.CanSeek && input.Length > limits.MaxBytes)
        {
            throw new PortableSessionException($"The file is larger than the import limit ({limits.MaxBytes / (1024 * 1024)} MB).");
        }

        // bounded read of the whole file (never more than MaxBytes + 1)
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = input.Read(chunk, 0, chunk.Length)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > limits.MaxBytes)
            {
                throw new PortableSessionException($"The file is larger than the import limit ({limits.MaxBytes / (1024 * 1024)} MB).");
            }
        }

        var bytes = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
        var newline = bytes.IndexOf((byte)'\n');
        if (newline <= 0 || newline > limits.MaxManifestBytes)
        {
            throw new PortableSessionException("This is not an EVA Pulse session file (no manifest).");
        }

        ManifestDto manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ManifestDto>(bytes[..newline], Json) ?? throw new PortableSessionException("Empty manifest.");
        }
        catch (JsonException ex)
        {
            throw new PortableSessionException("This is not an EVA Pulse session file (unreadable manifest).", ex);
        }

        if (manifest.Format != Format)
        {
            throw new PortableSessionException("This is not an EVA Pulse session file.");
        }

        if (manifest.Version != Version)
        {
            throw new PortableSessionException($"Unsupported session file version {manifest.Version} (this EVA Pulse reads version {Version}).");
        }

        var data = bytes[(newline + 1)..];
        if (manifest.DataBytes != data.Length)
        {
            throw new PortableSessionException("The file is truncated or was modified (size mismatch).");
        }

        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(data)), manifest.DataSha256, StringComparison.Ordinal))
        {
            throw new PortableSessionException("The file is damaged or was modified (checksum mismatch).");
        }

        if (manifest.Measurements > limits.MaxMeasurements || manifest.Events > limits.MaxEvents || manifest.Outages > limits.MaxOutages || manifest.Gaps > limits.MaxGaps
            || manifest.Measurements < 0 || manifest.Events < 0 || manifest.Outages < 0 || manifest.Gaps < 0)
        {
            throw new PortableSessionException("The session is larger than the import limits.");
        }

        DataDto dto;
        try
        {
            dto = JsonSerializer.Deserialize<DataDto>(data, Json) ?? throw new PortableSessionException("Empty session data.");
        }
        catch (JsonException ex)
        {
            throw new PortableSessionException("The session data is malformed.", ex);
        }

        return Validate(dto, manifest, limits);
    }

    private static PortableSession Validate(DataDto dto, ManifestDto manifest, Limits limits)
    {
        var s = dto.Session ?? throw new PortableSessionException("The session header is missing.");
        var id = ParseGuid(s.Id, "session id");
        if (manifest.SessionId != s.Id)
        {
            throw new PortableSessionException("The manifest and the session do not match.");
        }

        var measurements = dto.Measurements ?? [];
        var events = dto.Events ?? [];
        var outages = dto.Outages ?? [];
        var gaps = dto.Gaps ?? [];
        if (measurements.Count != manifest.Measurements || events.Count != manifest.Events || outages.Count != manifest.Outages || gaps.Count != manifest.Gaps)
        {
            throw new PortableSessionException("The item counts do not match the manifest.");
        }

        if (!IsName(s.State) || !Enum.TryParse<RecordingSessionState>(s.State, ignoreCase: false, out var state) || state == RecordingSessionState.Recording)
        {
            throw new PortableSessionException("The session state is invalid (only finalized or interrupted sessions can be imported).");
        }

        var start = ParseTime(s.StartUtc, "session start");
        var end = s.EndUtc is null ? (DateTimeOffset?)null : ParseTime(s.EndUtc, "session end");
        if (end < start)
        {
            throw new PortableSessionException("The session ends before it starts.");
        }

        var info = new RecordingSessionInfo
        {
            Id = id,
            SchemaVersion = s.SchemaVersion,
            Name = Text(s.Name, limits, "name", required: true)!,
            ModuleKind = Text(s.ModuleKind, limits, "module", required: true)!,
            ModuleInstanceId = ParseGuid(s.ModuleInstanceId, "module instance"),
            StartUtc = start,
            EndUtc = end,
            State = state,
            EndReason = Text(s.EndReason, limits, "end reason"),
            InterfaceId = Text(s.InterfaceId, limits, "interface id"),
            InterfaceName = Text(s.InterfaceName, limits, "interface"),
            Context = Text(s.Context, limits, "context"),
            PreRoll = s.PreRollMs is >= 0 and <= 3_600_000 ? TimeSpan.FromMilliseconds(s.PreRollMs) : throw new PortableSessionException("Invalid pre-roll."),
            Lost = s.Lost >= 0 ? s.Lost : throw new PortableSessionException("Invalid lost count."),
        };

        var seen = new HashSet<(string, Guid, long)>();
        var list = new List<RecordedMeasurement>(measurements.Count);
        foreach (var m in measurements)
        {
            var context = ParseGuid(m.ContextId, "measurement context");
            var consumer = Text(m.Consumer, limits, "consumer", required: true)!;
            if (m.Sequence < 0 || !seen.Add((consumer, context, m.Sequence)))
            {
                throw new PortableSessionException("A measurement identity is invalid or repeated.");
            }

            if (!IsName(m.Outcome) || !Enum.TryParse<ProbeOutcome>(m.Outcome, ignoreCase: false, out var outcome) || !Enum.IsDefined(outcome))
            {
                throw new PortableSessionException($"Unknown measurement outcome '{Short(m.Outcome)}'.");
            }

            if (m.RttMs is { } rtt && (outcome != ProbeOutcome.Success || !double.IsFinite(rtt) || rtt < 0 || rtt > 600_000))
            {
                throw new PortableSessionException("A round-trip time is invalid (only answered attempts carry one).");
            }

            list.Add(new RecordedMeasurement(id, consumer, Text(m.Probe, limits, "probe", required: true)!, context, m.Sequence, ParseTime(m.SentUtc, "send time"),
                Text(m.Target, limits, "target", required: true)!, Text(m.Protocol, limits, "protocol", required: true)!, outcome.ToString(), m.RttMs, m.PreRoll));
        }

        return new PortableSession(
            info,
            list,
            events.Select(e => new RecordedEvent(id, ParseTime(e.AtUtc, "event time"), Text(e.Kind, limits, "event kind", required: true)!,
                Text(e.Text, limits, "event text", required: true)!, Text(e.Probe, limits, "probe"), Text(e.Detail, limits, "detail"), Text(e.Evidence, limits, "evidence"),
                Text(e.Interface, limits, "interface"), Text(e.Protocol, limits, "protocol"), e.Count >= 0 ? e.Count : throw new PortableSessionException("Invalid event count."),
                e.PreRoll)).ToArray(),
            outages.Select(o => new RecordedOutage(id, ParseTime(o.StartUtc, "outage start"), o.EndUtc is null ? null : ParseTime(o.EndUtc, "outage end"),
                Known(o.Kind, ["LinkDown", "WifiDisconnected", "AdapterUnavailable"], "outage kind"), Known(o.EndKind, ["Open", "Restored", "ObservationEnded"], "outage end"),
                Text(o.EndReason, limits, "end reason"), o.StartObserved, Text(o.Interface, limits, "interface", required: true)!, Text(o.Evidence, limits, "evidence", required: true)!)).ToArray(),
            gaps.Select(g => new RecordingGap(id, ParseTime(g.FromUtc, "gap start"), ParseTime(g.ToUtc, "gap end"), g.Items >= 0 ? g.Items : throw new PortableSessionException("Invalid gap."),
                Text(g.Reason, limits, "gap reason", required: true)!)).ToArray());
    }

    /// <summary>Enum names only (Enum.TryParse would also accept numbers).</summary>
    private static bool IsName(string? value) => !string.IsNullOrEmpty(value) && value.Length <= 40 && value.All(char.IsAsciiLetter);

    private static string Known(string? value, string[] allowed, string what) =>
        value is not null && allowed.Contains(value, StringComparer.Ordinal) ? value : throw new PortableSessionException($"Invalid {what} '{Short(value)}'.");

    private static Guid ParseGuid(string? value, string what) =>
        Guid.TryParseExact(value, "D", out var id) ? id : throw new PortableSessionException($"Invalid {what}.");

    private static DateTimeOffset ParseTime(string? value, string what) =>
        value is not null && DateTimeOffset.TryParseExact(value, TimeFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
            ? time
            : throw new PortableSessionException($"Invalid {what} (UTC ISO 8601 expected).");

    private static string? Text(string? value, Limits limits, string what, bool required = false)
    {
        if (value is null)
        {
            return required ? throw new PortableSessionException($"Missing {what}.") : null;
        }

        if (value.Length > limits.MaxText || value.Any(c => char.IsControl(c) && c is not ('\t' or '\n' or '\r')))
        {
            throw new PortableSessionException($"Invalid {what} text.");
        }

        return value;
    }

    private static string Short(string? value) => value is null ? "(none)" : value.Length > 40 ? value[..40] + "…" : value;

    private static DataDto ToDto(PortableSession s) => new()
    {
        Session = ToDto(s.Session),
        Measurements = s.Measurements.Select(ToDto).ToList(),
        Events = s.Events.Select(ToDto).ToList(),
        Outages = s.Outages.Select(ToDto).ToList(),
        Gaps = s.Gaps.Select(ToDto).ToList(),
    };

    private static SessionDto ToDto(RecordingSessionInfo session) => new()
    {
        Id = session.Id.ToString("D"),
        SchemaVersion = session.SchemaVersion,
        Name = session.Name,
        ModuleKind = session.ModuleKind,
        ModuleInstanceId = session.ModuleInstanceId.ToString("D"),
        StartUtc = Time(session.StartUtc),
        EndUtc = session.EndUtc is { } end ? Time(end) : null,
        State = session.State.ToString(),
        EndReason = session.EndReason,
        InterfaceId = session.InterfaceId,
        InterfaceName = session.InterfaceName,
        Context = session.Context,
        PreRollMs = (long)session.PreRoll.TotalMilliseconds,
        Lost = session.Lost,
    };

    private static MeasurementDto ToDto(RecordedMeasurement m) => new()
    {
        Consumer = m.Consumer, Probe = m.Probe, ContextId = m.ContextId.ToString("D"), Sequence = m.Sequence, SentUtc = Time(m.SentUtc),
        Target = m.Target, Protocol = m.Protocol, Outcome = m.Outcome, RttMs = m.RoundTripMs, PreRoll = m.PreRoll,
    };

    private static EventDto ToDto(RecordedEvent e) => new()
    {
        AtUtc = Time(e.AtUtc), Kind = e.Kind, Text = e.Text, Probe = e.Probe, Detail = e.Detail, Evidence = e.Evidence, Interface = e.Interface,
        Protocol = e.Protocol, Count = e.Count, PreRoll = e.PreRoll,
    };

    private static OutageDto ToDto(RecordedOutage o) => new()
    {
        StartUtc = Time(o.StartUtc), EndUtc = o.EndUtc is { } end ? Time(end) : null, Kind = o.Kind, EndKind = o.EndKind, EndReason = o.EndReason,
        StartObserved = o.StartObserved, Interface = o.Interface, Evidence = o.Evidence,
    };

    private static GapDto ToDto(RecordingGap g) => new() { FromUtc = Time(g.FromUtc), ToUtc = Time(g.ToUtc), Items = g.Items, Reason = g.Reason };

    /// <summary>
    /// m5.1 — streaming export of one completed session (any length within the file limits): the data line is written to
    /// a scratch stream element by element (bounded memory), checked against the limits as it grows, then
    /// <see cref="Finish"/> writes the manifest (counts, size, SHA-256) and copies the data. Same format version 1 as
    /// <see cref="Write"/>; files are read by <see cref="Read"/> unchanged. A session above the limits is refused with
    /// its reason — never cut, split or written partially.
    /// </summary>
    public sealed class StreamingWriter : IRecordedSessionVisitor, IDisposable
    {
        private readonly Stream _scratch;
        private readonly Utf8JsonWriter _json;
        private readonly string _app;
        private readonly DateTimeOffset _exportedUtc;
        private readonly Limits _limits;
        private readonly long _budget;
        private RecordingSessionInfo? _session;
        private int _section = -1; // -1 before Begin, 0 measurements, 1 events, 2 outages, 3 gaps, 4 ended
        private long _measurements;
        private long _events;
        private long _outages;
        private long _gaps;

        /// <param name="scratch">Empty, readable, writable and seekable stream for the data line (e.g. a temporary file).</param>
        /// <param name="app">Application name recorded in the manifest.</param>
        /// <param name="exportedUtc">Export time.</param>
        /// <param name="limits">The import limits the file must respect (defaults: the documented limits).</param>
        public StreamingWriter(Stream scratch, string app, DateTimeOffset exportedUtc, Limits? limits = null)
        {
            _scratch = scratch ?? throw new ArgumentNullException(nameof(scratch));
            _app = app;
            _exportedUtc = exportedUtc;
            _limits = limits ?? new Limits();
            _budget = _limits.MaxBytes - _limits.MaxManifestBytes - 1;
            _json = new Utf8JsonWriter(scratch, new JsonWriterOptions { Indented = false, SkipValidation = false });
        }

        /// <summary>Bytes of the data line so far.</summary>
        public long DataBytes => _json.BytesCommitted + _json.BytesPending;

        /// <summary>Approximate file size of a session before exporting it (measured average sizes; a guide, the real check is while writing).</summary>
        public static long Estimate(RecordedCounts counts)
        {
            ArgumentNullException.ThrowIfNull(counts);
            return 2048 + (counts.Measurements * 290) + (counts.Events * 420) + (counts.Outages * 360) + (counts.Gaps * 140);
        }

        public void Begin(RecordingSessionInfo session, RecordedCounts counts, RecordingRange? range)
        {
            ArgumentNullException.ThrowIfNull(session);
            ArgumentNullException.ThrowIfNull(counts);
            if (range is not null)
            {
                throw new ArgumentException("A session file always holds the whole session.", nameof(range));
            }

            if (session.State == RecordingSessionState.Recording)
            {
                throw new PortableSessionException("A session that is still recording cannot be exported. Stop the recording first.");
            }

            if (counts.Measurements > _limits.MaxMeasurements || counts.Events > _limits.MaxEvents || counts.Outages > _limits.MaxOutages || counts.Gaps > _limits.MaxGaps)
            {
                throw new PortableSessionException(string.Create(CultureInfo.InvariantCulture,
                    $"This session ({counts.Measurements:N0} measurements, {counts.Events:N0} events) is larger than a session file can hold (at most {_limits.MaxMeasurements:N0} measurements, {_limits.MaxEvents:N0} events). Nothing was written. Use “Complete CSV archive…” to export all of it."));
            }

            _session = session;
            _json.WriteStartObject();
            _json.WritePropertyName("session");
            JsonSerializer.Serialize(_json, ToDto(session), Json);
            _json.WriteStartArray("measurements");
            _section = 0;
            Check();
        }

        public void Measurement(RecordedMeasurement measurement)
        {
            Advance(0);
            JsonSerializer.Serialize(_json, ToDto(measurement), Json);
            _measurements++;
            Check();
        }

        public void Event(RecordedEvent recordedEvent)
        {
            Advance(1);
            JsonSerializer.Serialize(_json, ToDto(recordedEvent), Json);
            _events++;
            Check();
        }

        public void Outage(RecordedOutage outage)
        {
            Advance(2);
            JsonSerializer.Serialize(_json, ToDto(outage), Json);
            _outages++;
            Check();
        }

        public void Gap(RecordingGap gap)
        {
            Advance(3);
            JsonSerializer.Serialize(_json, ToDto(gap), Json);
            _gaps++;
            Check();
        }

        public void End()
        {
            Advance(3);
            _json.WriteEndArray();
            _json.WriteEndObject();
            _json.Flush();
            _section = 4;
            Check();
        }

        /// <summary>Writes the manifest and the data line to <paramref name="output"/>.</summary>
        public void Finish(Stream output)
        {
            ArgumentNullException.ThrowIfNull(output);
            if (_section != 4 || _session is null)
            {
                throw new InvalidOperationException("The session was not read completely.");
            }

            _scratch.Position = 0;
            var hash = SHA256.HashData(_scratch);
            var manifest = new ManifestDto
            {
                Format = Format,
                Version = Version,
                ExportedUtc = Time(_exportedUtc),
                App = _app,
                SessionId = _session.Id.ToString("D"),
                Measurements = checked((int)_measurements),
                Events = checked((int)_events),
                Outages = checked((int)_outages),
                Gaps = checked((int)_gaps),
                DataBytes = _scratch.Length,
                DataSha256 = Convert.ToHexStringLower(hash),
            };
            output.Write(JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
            output.WriteByte((byte)'\n');
            _scratch.Position = 0;
            _scratch.CopyTo(output);
        }

        public void Dispose() => _json.Dispose();

        private void Advance(int section)
        {
            if (_section < 0 || _section > section || _section == 4)
            {
                throw new InvalidOperationException("Session items must come in order: measurements, events, outages, gaps.");
            }

            while (_section < section)
            {
                _json.WriteEndArray();
                _section++;
                _json.WriteStartArray(_section switch { 1 => "events", 2 => "outages", _ => "gaps" });
            }
        }

        private void Check()
        {
            if (_json.BytesPending > 64 * 1024)
            {
                _json.Flush();
            }

            if (DataBytes > _budget)
            {
                throw new PortableSessionException(string.Create(CultureInfo.InvariantCulture,
                    $"This session does not fit in a session file: it would exceed the {_limits.MaxBytes / (1024 * 1024)} MB import limit. Nothing was written. Use “Complete CSV archive…” to export all of it."));
            }
        }
    }

    private sealed class ManifestDto
    {
        public string? Format { get; set; }
        public int Version { get; set; }
        public string? ExportedUtc { get; set; }
        public string? App { get; set; }
        public string? SessionId { get; set; }
        public int Measurements { get; set; }
        public int Events { get; set; }
        public int Outages { get; set; }
        public int Gaps { get; set; }
        public long DataBytes { get; set; }
        public string? DataSha256 { get; set; }
    }

    private sealed class DataDto
    {
        public SessionDto? Session { get; set; }
        public List<MeasurementDto>? Measurements { get; set; }
        public List<EventDto>? Events { get; set; }
        public List<OutageDto>? Outages { get; set; }
        public List<GapDto>? Gaps { get; set; }
    }

    private sealed class SessionDto
    {
        public string? Id { get; set; }
        public int SchemaVersion { get; set; }
        public string? Name { get; set; }
        public string? ModuleKind { get; set; }
        public string? ModuleInstanceId { get; set; }
        public string? StartUtc { get; set; }
        public string? EndUtc { get; set; }
        public string? State { get; set; }
        public string? EndReason { get; set; }
        public string? InterfaceId { get; set; }
        public string? InterfaceName { get; set; }
        public string? Context { get; set; }
        public long PreRollMs { get; set; }
        public long Lost { get; set; }
    }

    private sealed class MeasurementDto
    {
        public string? Consumer { get; set; }
        public string? Probe { get; set; }
        public string? ContextId { get; set; }
        public long Sequence { get; set; }
        public string? SentUtc { get; set; }
        public string? Target { get; set; }
        public string? Protocol { get; set; }
        public string? Outcome { get; set; }
        public double? RttMs { get; set; }
        public bool PreRoll { get; set; }
    }

    private sealed class EventDto
    {
        public string? AtUtc { get; set; }
        public string? Kind { get; set; }
        public string? Text { get; set; }
        public string? Probe { get; set; }
        public string? Detail { get; set; }
        public string? Evidence { get; set; }
        public string? Interface { get; set; }
        public string? Protocol { get; set; }
        public int Count { get; set; }
        public bool PreRoll { get; set; }
    }

    private sealed class OutageDto
    {
        public string? StartUtc { get; set; }
        public string? EndUtc { get; set; }
        public string? Kind { get; set; }
        public string? EndKind { get; set; }
        public string? EndReason { get; set; }
        public bool StartObserved { get; set; }
        public string? Interface { get; set; }
        public string? Evidence { get; set; }
    }

    private sealed class GapDto
    {
        public string? FromUtc { get; set; }
        public string? ToUtc { get; set; }
        public long Items { get; set; }
        public string? Reason { get; set; }
    }
}

/// <summary>
/// 6.5-m5 — CSV export (RFC 4180, UTF-8, comma, invariant culture, "." decimal, UTC ISO 8601). Text fields that a
/// spreadsheet could execute (starting with = + - @ tab or CR) are prefixed with an apostrophe; numbers are written as
/// numbers. Missing values are empty cells (an unanswered attempt has an empty rtt_ms — never 0). One file per table:
/// measurements, events, outages, gaps (outage spans are never flattened into sample rows).
/// </summary>
public static class RecordingCsv
{
    public static readonly string MeasurementsHeader = "sent_utc,probe,target,protocol,outcome,rtt_ms,context_id,sequence,consumer,pre_roll";
    public static readonly string EventsHeader = "at_utc,kind,text,probe,detail,evidence,interface,protocol,count,pre_roll";
    public static readonly string OutagesHeader = "start_utc,end_utc,kind,end_kind,end_reason,start_observed,interface,evidence";
    public static readonly string GapsHeader = "from_utc,to_utc,items,reason";

    public static void WriteMeasurements(TextWriter writer, IEnumerable<RecordedMeasurement> rows)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(rows);
        writer.Write(MeasurementsHeader + "\r\n");
        foreach (var m in rows)
        {
            Write(writer, m);
        }
    }

    /// <summary>m5.1: one measurement row (streaming exports).</summary>
    public static void Write(TextWriter writer, RecordedMeasurement m)
    {
        ArgumentNullException.ThrowIfNull(m);
        Row(writer, PortableSessionFile.Time(m.SentUtc), Cell(m.Probe), Cell(m.Target), Cell(m.Protocol), Cell(m.Outcome),
            m.RoundTripMs is { } rtt ? rtt.ToString("0.###", CultureInfo.InvariantCulture) : string.Empty,
            m.ContextId.ToString("D"), m.Sequence.ToString(CultureInfo.InvariantCulture), Cell(m.Consumer), m.PreRoll ? "true" : "false");
    }

    public static void WriteEvents(TextWriter writer, IEnumerable<RecordedEvent> rows)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(rows);
        writer.Write(EventsHeader + "\r\n");
        foreach (var e in rows)
        {
            Write(writer, e);
        }
    }

    /// <summary>m5.1: one event row.</summary>
    public static void Write(TextWriter writer, RecordedEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        Row(writer, PortableSessionFile.Time(e.AtUtc), Cell(e.Kind), Cell(e.Text), Cell(e.Probe), Cell(e.Detail), Cell(e.Evidence), Cell(e.Interface),
            Cell(e.Protocol), e.Count.ToString(CultureInfo.InvariantCulture), e.PreRoll ? "true" : "false");
    }

    public static void WriteOutages(TextWriter writer, IEnumerable<RecordedOutage> rows)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(rows);
        writer.Write(OutagesHeader + "\r\n");
        foreach (var o in rows)
        {
            Write(writer, o);
        }
    }

    /// <summary>m5.1: one outage row (as stored).</summary>
    public static void Write(TextWriter writer, RecordedOutage o)
    {
        ArgumentNullException.ThrowIfNull(o);
        Row(writer, PortableSessionFile.Time(o.StartUtc), o.EndUtc is { } end ? PortableSessionFile.Time(end) : string.Empty, Cell(o.Kind), Cell(o.EndKind),
            Cell(o.EndReason), o.StartObserved ? "true" : "false", Cell(o.Interface), Cell(o.Evidence));
    }

    public static void WriteGaps(TextWriter writer, IEnumerable<RecordingGap> rows)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(rows);
        writer.Write(GapsHeader + "\r\n");
        foreach (var g in rows)
        {
            Write(writer, g);
        }
    }

    /// <summary>m5.1: one writer-gap row.</summary>
    public static void Write(TextWriter writer, RecordingGap g)
    {
        ArgumentNullException.ThrowIfNull(g);
        Row(writer, PortableSessionFile.Time(g.FromUtc), PortableSessionFile.Time(g.ToUtc), g.Items.ToString(CultureInfo.InvariantCulture), Cell(g.Reason));
    }

    /// <summary>Quotes when needed and neutralizes spreadsheet formulas in untrusted text.</summary>
    public static string Cell(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            text = "'" + text;
        }

        return text.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : text;
    }

    private static void Row(TextWriter writer, params string[] cells)
    {
        writer.Write(string.Join(',', cells));
        writer.Write("\r\n");
    }
}
