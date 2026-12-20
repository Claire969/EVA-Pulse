using System.Globalization;
using System.Text;
using EvaPulse.Core.Recording;
using Microsoft.Data.Sqlite;

namespace EvaPulse.Storage;

/// <summary>Session queries shared by the writer's sink and the read-only archive (schema 1 and 2).</summary>
internal static class RecordingQueries
{
    public static RecordingPage List(SqliteConnection connection, SqliteTransaction? transaction, RecordingQuery query, int schemaVersion)
    {
        var provenance = schemaVersion >= 2
            ? "s.origin, s.source_session_id, s.source_app, s.imported_utc"
            : "'local', NULL, NULL, NULL";
        var where = new StringBuilder("WHERE 1 = 1");
        var parameters = new List<(string, object?)>();
        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            where.Append(" AND (s.name LIKE $text ESCAPE '\\' OR IFNULL(s.interface_name, '') LIKE $text ESCAPE '\\' OR IFNULL(s.context, '') LIKE $text ESCAPE '\\')");
            parameters.Add(("$text", "%" + query.Text.Trim().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal) + "%"));
        }

        if (query.Id is { } id)
        {
            where.Append(" AND s.id = $sid"); // m5.1: one session (no count of every other session)
            parameters.Add(("$sid", id.ToString("D", CultureInfo.InvariantCulture)));
        }

        if (query.State is { } state)
        {
            where.Append(" AND s.state = $state");
            parameters.Add(("$state", state.ToString()));
        }

        if (query.Origin is { } origin)
        {
            where.Append(schemaVersion >= 2 ? " AND s.origin = $origin" : " AND 'local' = $origin");
            parameters.Add(("$origin", origin));
        }

        var order = query.Sort switch
        {
            RecordingSort.OldestFirst => "s.start_utc ASC",
            RecordingSort.Name => "s.name COLLATE NOCASE ASC, s.start_utc DESC",
            RecordingSort.LongestFirst => "(julianday(COALESCE(s.end_utc, s.last_utc, s.start_utc)) - julianday(s.start_utc)) DESC",
            _ => "s.start_utc DESC",
        };
        var limit = Math.Clamp(query.Limit, 1, int.MaxValue);
        var offset = Math.Max(0, query.Offset);

        long total;
        using (var count = connection.CreateCommand())
        {
            count.Transaction = transaction;
            count.CommandText = $"SELECT COUNT(*) FROM session s {where};";
            Bind(count, parameters);
            total = Convert.ToInt64(count.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        var sessions = new List<RecordingSessionInfo>();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT s.id, s.name, s.module_kind, s.module_instance, s.schema_version, s.start_utc, s.end_utc, s.state, s.end_reason,
                   s.interface_id, s.interface_name, s.context, s.preroll_ms, s.protected, s.lost,
                   (SELECT COUNT(*) FROM session_measurement m WHERE m.session_id = s.id),
                   (SELECT COUNT(*) FROM event e WHERE e.session_id = s.id),
                   {provenance}
            FROM session s {where} ORDER BY {order} LIMIT $limit OFFSET $offset;
            """;
        Bind(command, parameters);
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            sessions.Add(Session(reader));
        }

        return new RecordingPage(sessions, (int)Math.Min(total, int.MaxValue), offset);
    }

    private static RecordingSessionInfo Session(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)),
        Name = reader.GetString(1),
        ModuleKind = reader.GetString(2),
        ModuleInstanceId = Guid.Parse(reader.GetString(3)),
        SchemaVersion = reader.GetInt32(4),
        StartUtc = SqliteRecordingSink.ParseUtc(reader.GetString(5)),
        EndUtc = reader.IsDBNull(6) ? null : SqliteRecordingSink.ParseUtc(reader.GetString(6)),
        State = Enum.Parse<RecordingSessionState>(reader.GetString(7)),
        EndReason = reader.IsDBNull(8) ? null : reader.GetString(8),
        InterfaceId = reader.IsDBNull(9) ? null : reader.GetString(9),
        InterfaceName = reader.IsDBNull(10) ? null : reader.GetString(10),
        Context = reader.IsDBNull(11) ? null : reader.GetString(11),
        PreRoll = TimeSpan.FromMilliseconds(reader.GetInt64(12)),
        Protected = reader.GetInt64(13) != 0,
        Lost = reader.GetInt64(14),
        Measurements = reader.GetInt64(15),
        Events = reader.GetInt64(16),
        Origin = reader.GetString(17),
        SourceSessionId = reader.IsDBNull(18) ? null : Guid.Parse(reader.GetString(18)),
        SourceApp = reader.IsDBNull(19) ? null : reader.GetString(19),
        ImportedUtc = reader.IsDBNull(20) ? null : SqliteRecordingSink.ParseUtc(reader.GetString(20)),
    };

    private static void Bind(SqliteCommand command, List<(string Name, object? Value)> parameters)
    {
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
    }
}

/// <summary>
/// 6.5-m5 — read-only access to the recordings for the Session Manager. Opens the file read-only (never creates it: no
/// database → empty list), reads inside one transaction (a consistent WAL snapshot while other sessions are being
/// written by the shared writer), off the UI thread, cancellable, and bounded (pages; a review loads at most
/// <c>maxMeasurements</c> and says when there were more).
/// </summary>
public sealed class SqliteRecordingArchive : IRecordingArchive
{
    public SqliteRecordingArchive(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Location = path;
    }

    public string? Location { get; }

    public bool Exists => File.Exists(Location);

    public Task<RecordingPage> ListAsync(RecordingQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Exists
            ? Task.Run(() => Read(cancellationToken, (c, t, version) => RecordingQueries.List(c, t, query, version)), cancellationToken)
            : Task.FromResult(RecordingPage.Empty);
    }

    public Task<RecordedSessionData?> LoadAsync(Guid sessionId, int maxMeasurements, CancellationToken cancellationToken = default) =>
        Exists
            ? Task.Run(() => Read(cancellationToken, (c, t, version) => Load(c, t, version, sessionId, Math.Max(1, maxMeasurements), cancellationToken)), cancellationToken)
            : Task.FromResult<RecordedSessionData?>(null);

    // ----- 6.5-m5.1: long sessions — overview, windows and streaming, each from one read snapshot -------------------

    /// <summary>Outage rows and gaps returned by an overview (the counts are always exact).</summary>
    public const int OverviewRowLimit = 50_000;

    public Task<RecordingOverview?> OverviewAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
        Exists
            ? Task.Run(() => Read(cancellationToken, (c, t, version) => Overview(new Snapshot(c, t, version, sessionId, cancellationToken))), cancellationToken)
            : Task.FromResult<RecordingOverview?>(null);

    public Task<RecordedWindow?> WindowAsync(Guid sessionId, RecordingWindowRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Exists
            ? Task.Run(() => Read(cancellationToken, (c, t, version) => Window(new Snapshot(c, t, version, sessionId, cancellationToken), request)), cancellationToken)
            : Task.FromResult<RecordedWindow?>(null);
    }

    public Task<RecordedCounts?> ReadAsync(Guid sessionId, RecordingRange? range, IRecordedSessionVisitor visitor, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        return Exists
            ? Task.Run(() => Read(cancellationToken, (c, t, version) => StreamSession(new Snapshot(c, t, version, sessionId, cancellationToken), range, visitor, progress)), cancellationToken)
            : Task.FromResult<RecordedCounts?>(null);
    }

    /// <summary>One read transaction on one session.</summary>
    private sealed record Snapshot(SqliteConnection Connection, SqliteTransaction Transaction, int Version, Guid Id, CancellationToken Cancellation)
    {
        public string Key { get; } = Id.ToString("D", CultureInfo.InvariantCulture);

        public SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
        {
            var command = Connection.CreateCommand();
            command.Transaction = Transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$id", Key);
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }

            return command;
        }

        public long Count(string sql, params (string Name, object? Value)[] parameters)
        {
            using var command = Command(sql, parameters);
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Session, true bounds and counts, used by every m5.1 read (null: no such session).</summary>
    private sealed record Bounds(RecordingSessionInfo Session, DateTimeOffset First, DateTimeOffset Last, RecordedCounts Counts, bool Indexed);

    private static Bounds? Measure(Snapshot s)
    {
        var session = RecordingQueries.List(s.Connection, s.Transaction, new RecordingQuery { Id = s.Id, Limit = 1 }, s.Version).Sessions.FirstOrDefault();
        if (session is null)
        {
            return null;
        }

        var indexed = HasTimeIndex(s);
        var measurements = s.Count("SELECT COUNT(*) FROM session_measurement WHERE session_id = $id;");
        var counts = new RecordedCounts(
            measurements,
            s.Count("SELECT COUNT(*) FROM event WHERE session_id = $id;"),
            s.Count("SELECT COUNT(*) FROM outage WHERE session_id = $id;"),
            s.Count("SELECT COUNT(*) FROM gap WHERE session_id = $id;"));

        DateTimeOffset? first = null, last = null;
        if (measurements > 0)
        {
            if (indexed)
            {
                // The recorder only adds attempts sent from Record on (plus the pre-roll): search the time index from a
                // bound just before the start, then prove the bounds hold every attributed measurement (exact count).
                var end = session.EndUtc ?? DateTimeOffset.UtcNow;
                var low = Utc(session.StartUtc - session.PreRoll - TimeSpan.FromMinutes(10));
                var high = Utc((end > session.StartUtc ? end : session.StartUtc) + TimeSpan.FromMinutes(10));
                var lastUtc = Scalar(s, "SELECT last_utc FROM session WHERE id = $id;");
                if (lastUtc is not null && string.CompareOrdinal(lastUtc, high) > 0)
                {
                    high = Utc(SqliteRecordingSink.ParseUtc(lastUtc) + TimeSpan.FromMinutes(10));
                }

                var a = Scalar(s, $"SELECT m.sent_utc FROM {Indexed} WHERE m.sent_utc >= $low ORDER BY m.sent_utc LIMIT 1;", ("$low", low));
                var b = Scalar(s, $"SELECT m.sent_utc FROM {Indexed} WHERE m.sent_utc <= $high ORDER BY m.sent_utc DESC LIMIT 1;", ("$high", high));
                if (a is not null && b is not null
                    && s.Count($"SELECT COUNT(*) FROM {Indexed} WHERE m.sent_utc >= $a AND m.sent_utc <= $b;", ("$a", a), ("$b", b)) == measurements)
                {
                    first = SqliteRecordingSink.ParseUtc(a);
                    last = SqliteRecordingSink.ParseUtc(b);
                }
            }

            if (first is null)
            {
                // exact whatever the times (older database without the index, or an imported session with unusual times)
                using var command = s.Command("""
                    SELECT MIN(m.sent_utc), MAX(m.sent_utc) FROM session_measurement sm JOIN measurement m ON m.id = sm.measurement_id
                    WHERE sm.session_id = $id;
                    """);
                using var reader = command.ExecuteReader();
                reader.Read();
                first = SqliteRecordingSink.ParseUtc(reader.GetString(0));
                last = SqliteRecordingSink.ParseUtc(reader.GetString(1));
            }
        }

        var times = new List<DateTimeOffset> { session.StartUtc };
        if (session.EndUtc is { } sessionEnd)
        {
            times.Add(sessionEnd);
        }

        if (first is { } f)
        {
            times.Add(f);
            times.Add(last!.Value);
        }

        foreach (var sql in new[]
        {
            "SELECT MIN(at_utc) FROM event WHERE session_id = $id;", "SELECT MAX(at_utc) FROM event WHERE session_id = $id;",
            "SELECT MIN(start_utc) FROM outage WHERE session_id = $id;", "SELECT MAX(COALESCE(end_utc, start_utc)) FROM outage WHERE session_id = $id;",
            "SELECT MIN(from_utc) FROM gap WHERE session_id = $id;", "SELECT MAX(to_utc) FROM gap WHERE session_id = $id;",
        })
        {
            if (Scalar(s, sql) is { } value)
            {
                times.Add(SqliteRecordingSink.ParseUtc(value));
            }
        }

        return new Bounds(session, times.Min(), times.Max(), counts, indexed);
    }

    /// <summary>Measurements of the session by the time index (the outer loop is the index; the attribution is a covering lookup).</summary>
    private const string Indexed = "measurement m INDEXED BY ix_measurement_sent CROSS JOIN session_measurement sm ON sm.session_id = $id AND sm.measurement_id = m.id";

    private static RecordingOverview? Overview(Snapshot s)
    {
        if (Measure(s) is not { } bounds)
        {
            return null;
        }

        var outages = new List<RecordedOutage>();
        using (var command = s.Command($"""
            SELECT start_utc, end_utc, kind, end_kind, end_reason, start_observed, interface, evidence FROM outage
            WHERE session_id = $id ORDER BY start_utc LIMIT {OverviewRowLimit};
            """))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                outages.Add(Outage(s.Id, reader));
            }
        }

        var gaps = new List<RecordingGap>();
        using (var command = s.Command($"SELECT from_utc, to_utc, items, reason FROM gap WHERE session_id = $id ORDER BY from_utc LIMIT {OverviewRowLimit};"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                gaps.Add(Gap(s.Id, reader));
            }
        }

        return new RecordingOverview(bounds.Session, bounds.First, bounds.Last, bounds.Counts, outages, gaps, DateTimeOffset.UtcNow) { IndexedRanges = bounds.Indexed };
    }

    private static bool HasTimeIndex(Snapshot s) => s.Count("SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'ix_measurement_sent';") > 0;

    private static RecordedWindow? Window(Snapshot s, RecordingWindowRequest request)
    {
        if (s.Count("SELECT COUNT(*) FROM session WHERE id = $id;") == 0)
        {
            return null; // a window does not need the session's bounds: no extra work per zoom / pan
        }

        var bounds = new Bounds(null!, default, default, new RecordedCounts(0, 0, 0, 0), HasTimeIndex(s));

        var range = request.Range;
        var inRange = CountMeasurements(s, bounds, range);
        var builder = new RecordingWindowBuilder(request) { ForceReduced = inRange > request.RawLimit };
        Measurements(s, bounds, range, narrow: inRange > request.RawLimit, builder.Add, null);

        var from = Utc(range.FromUtc);
        var to = Utc(range.ToUtc);
        var eventsInRange = s.Count("SELECT COUNT(*) FROM event WHERE session_id = $id AND at_utc >= $from AND at_utc <= $to;", ("$from", from), ("$to", to));
        var events = new List<RecordedEvent>();
        using (var command = s.Command("""
            SELECT at_utc, kind, text, probe, detail, evidence, interface, protocol, count, preroll FROM event
            WHERE session_id = $id AND at_utc >= $from AND at_utc <= $to ORDER BY at_utc, id LIMIT $limit;
            """, ("$from", from), ("$to", to), ("$limit", (long)Math.Max(0, request.MaxEvents))))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                events.Add(Event(s.Id, reader));
            }
        }

        return builder.Build(events, eventsInRange);
    }

    private static RecordedCounts? StreamSession(Snapshot s, RecordingRange? range, IRecordedSessionVisitor visitor, IProgress<double>? progress)
    {
        if (Measure(s) is not { } bounds)
        {
            return null;
        }

        var scope = range ?? new RecordingRange(bounds.First, bounds.Last);
        var from = Utc(scope.FromUtc);
        var to = Utc(scope.ToUtc);
        var counts = range is null
            ? bounds.Counts
            : new RecordedCounts(
                CountMeasurements(s, bounds, scope),
                s.Count("SELECT COUNT(*) FROM event WHERE session_id = $id AND at_utc >= $from AND at_utc <= $to;", ("$from", from), ("$to", to)),
                s.Count($"SELECT COUNT(*) FROM outage WHERE session_id = $id AND {OutageMeets};", ("$from", from), ("$to", to)),
                s.Count($"SELECT COUNT(*) FROM gap WHERE session_id = $id AND {GapMeets};", ("$from", from), ("$to", to)));

        visitor.Begin(bounds.Session, counts, range);
        var span = Math.Max(1, scope.Length.Ticks);
        long rows = 0;
        Measurements(s, bounds, scope, narrow: false, visitor.Measurement, m =>
        {
            if ((++rows & 8191) == 0)
            {
                progress?.Report(Math.Clamp((double)(m.SentUtc - scope.FromUtc).Ticks / span, 0, 1) * 0.97);
            }
        });

        var eventFilter = range is null ? string.Empty : " AND at_utc >= $from AND at_utc <= $to";
        using (var command = s.Command($"""
            SELECT at_utc, kind, text, probe, detail, evidence, interface, protocol, count, preroll FROM event
            WHERE session_id = $id{eventFilter} ORDER BY at_utc, id;
            """, ("$from", from), ("$to", to)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                s.Cancellation.ThrowIfCancellationRequested();
                visitor.Event(Event(s.Id, reader));
            }
        }

        var outageFilter = range is null ? string.Empty : " AND " + OutageMeets;
        using (var command = s.Command($"""
            SELECT start_utc, end_utc, kind, end_kind, end_reason, start_observed, interface, evidence FROM outage
            WHERE session_id = $id{outageFilter} ORDER BY start_utc;
            """, ("$from", from), ("$to", to)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                visitor.Outage(Outage(s.Id, reader));
            }
        }

        var gapFilter = range is null ? string.Empty : " AND " + GapMeets;
        using (var command = s.Command($"SELECT from_utc, to_utc, items, reason FROM gap WHERE session_id = $id{gapFilter} ORDER BY from_utc, id;", ("$from", from), ("$to", to)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                visitor.Gap(Gap(s.Id, reader));
            }
        }

        s.Cancellation.ThrowIfCancellationRequested();
        visitor.End();
        progress?.Report(1);
        return counts;
    }

    /// <summary>An outage row meets [from, to]: it started before the end and had not ended before the start (an open row reaches the end).</summary>
    private const string OutageMeets = "start_utc <= $to AND (end_utc IS NULL OR end_utc >= $from)";

    private const string GapMeets = "from_utc <= $to AND to_utc >= $from";

    private static long CountMeasurements(Snapshot s, Bounds bounds, RecordingRange range) => bounds.Indexed
        ? s.Count($"SELECT COUNT(*) FROM {Indexed} WHERE m.sent_utc >= $from AND m.sent_utc <= $to;", ("$from", Utc(range.FromUtc)), ("$to", Utc(range.ToUtc)))
        : s.Count("""
            SELECT COUNT(*) FROM session_measurement sm JOIN measurement m ON m.id = sm.measurement_id
            WHERE sm.session_id = $id AND m.sent_utc >= $from AND m.sent_utc <= $to;
            """, ("$from", Utc(range.FromUtc)), ("$to", Utc(range.ToUtc)));

    /// <summary>
    /// Streams the session's measurements of a range in send order. Narrow: only what a reduction needs (no consumer,
    /// protocol, sequence). Repeated texts are shared (bounded pool), context ids parsed once per run.
    /// </summary>
    private static void Measurements(Snapshot s, Bounds bounds, RecordingRange range, bool narrow, Action<RecordedMeasurement> sink, Action<RecordedMeasurement>? after)
    {
        var columns = narrow
            ? "'' AS consumer, sm.probe, m.context_id, 0 AS sequence, m.sent_utc, m.target, '' AS protocol, m.outcome, m.rtt_ms, sm.preroll"
            : "sm.consumer, sm.probe, m.context_id, m.sequence, m.sent_utc, m.target, m.protocol, m.outcome, m.rtt_ms, sm.preroll";
        var sql = bounds.Indexed
            ? $"SELECT {columns} FROM {Indexed} WHERE m.sent_utc >= $from AND m.sent_utc <= $to ORDER BY m.sent_utc, m.id;"
            : $"""
              SELECT {columns} FROM session_measurement sm JOIN measurement m ON m.id = sm.measurement_id
              WHERE sm.session_id = $id AND m.sent_utc >= $from AND m.sent_utc <= $to ORDER BY m.sent_utc, m.id;
              """;
        var pool = new Dictionary<string, string>(StringComparer.Ordinal);
        string Shared(string text)
        {
            if (pool.TryGetValue(text, out var shared))
            {
                return shared;
            }

            if (pool.Count < 4096)
            {
                pool.Add(text, text);
            }

            return text;
        }

        string? lastContextText = null;
        var lastContext = Guid.Empty;
        long rows = 0;
        using var command = s.Command(sql, ("$from", Utc(range.FromUtc)), ("$to", Utc(range.ToUtc)));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if ((++rows & 4095) == 0)
            {
                s.Cancellation.ThrowIfCancellationRequested();
            }

            var contextText = reader.GetString(2);
            if (!string.Equals(contextText, lastContextText, StringComparison.Ordinal))
            {
                lastContext = Guid.Parse(contextText);
                lastContextText = contextText;
            }

            var m = new RecordedMeasurement(s.Id, Shared(reader.GetString(0)), Shared(reader.GetString(1)), lastContext, reader.GetInt64(3),
                SqliteRecordingSink.ParseUtc(reader.GetString(4)), Shared(reader.GetString(5)), Shared(reader.GetString(6)), Shared(reader.GetString(7)),
                reader.IsDBNull(8) ? null : reader.GetDouble(8), reader.GetInt64(9) != 0);
            sink(m);
            after?.Invoke(m);
        }
    }

    private static string? Scalar(Snapshot s, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = s.Command(sql, parameters);
        return command.ExecuteScalar() as string;
    }

    private static string Utc(DateTimeOffset value) => SqliteRecordingSink.Utc(value);

    private static RecordedEvent Event(Guid id, SqliteDataReader reader) =>
        new(id, SqliteRecordingSink.ParseUtc(reader.GetString(0)), reader.GetString(1), reader.GetString(2), Opt(reader, 3), Opt(reader, 4),
            Opt(reader, 5), Opt(reader, 6), Opt(reader, 7), reader.GetInt32(8), reader.GetInt64(9) != 0);

    private static RecordedOutage Outage(Guid id, SqliteDataReader reader) =>
        new(id, SqliteRecordingSink.ParseUtc(reader.GetString(0)), reader.IsDBNull(1) ? null : SqliteRecordingSink.ParseUtc(reader.GetString(1)),
            reader.GetString(2), reader.GetString(3), Opt(reader, 4), reader.GetInt64(5) != 0, reader.GetString(6), reader.GetString(7));

    private static RecordingGap Gap(Guid id, SqliteDataReader reader) =>
        new(id, SqliteRecordingSink.ParseUtc(reader.GetString(0)), SqliteRecordingSink.ParseUtc(reader.GetString(1)), reader.GetInt64(2), reader.GetString(3));

    private T Read<T>(CancellationToken cancellationToken, Func<SqliteConnection, SqliteTransaction, int, T> read)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Location,
                Mode = SqliteOpenMode.ReadWrite, // never creates; only SELECTs are issued (read-write so a WAL file can be read without its -shm)
                Cache = SqliteCacheMode.Private,
                Pooling = false,
                DefaultTimeout = 5,
            }.ToString());
            connection.Open();
            using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout = 2000;";
                pragma.ExecuteNonQuery();
            }

            using var transaction = connection.BeginTransaction(deferred: true); // one snapshot for the whole read
            int version;
            using (var v = connection.CreateCommand())
            {
                v.Transaction = transaction;
                v.CommandText = "PRAGMA user_version;";
                version = Convert.ToInt32(v.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            if (version > RecordingSchema.Version)
            {
                throw new RecordingStorageException($"the recording database was created by a newer EVA Pulse (schema {version}).", fatal: true);
            }

            if (version == 0)
            {
                throw new RecordingStorageException("the recording database is not initialized yet.", fatal: false);
            }

            return read(connection, transaction, version); // cancellation is checked while rows are read
        }
        catch (SqliteException ex)
        {
            throw new RecordingStorageException($"the recordings could not be read (storage error {ex.SqliteErrorCode}).", fatal: false, ex);
        }
    }

    private static RecordedSessionData? Load(SqliteConnection c, SqliteTransaction t, int version, Guid id, int max, CancellationToken cancellationToken)
    {
        var session = RecordingQueries.List(c, t, new RecordingQuery { Id = id, Limit = 1 }, version).Sessions.FirstOrDefault();
        if (session is null)
        {
            return null;
        }

        var key = id.ToString("D", CultureInfo.InvariantCulture);
        var measurements = new List<RecordedMeasurement>();
        var truncated = false;
        using (var command = c.CreateCommand())
        {
            command.Transaction = t;
            command.CommandText = """
                SELECT sm.consumer, sm.probe, m.context_id, m.sequence, m.sent_utc, m.target, m.protocol, m.outcome, m.rtt_ms, sm.preroll
                FROM session_measurement sm JOIN measurement m ON m.id = sm.measurement_id
                WHERE sm.session_id = $id ORDER BY m.sent_utc, m.sequence LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$id", key);
            command.Parameters.AddWithValue("$limit", (long)max + 1);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if ((measurements.Count & 1023) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (measurements.Count == max)
                {
                    truncated = true;
                    break;
                }

                measurements.Add(new RecordedMeasurement(id, reader.GetString(0), reader.GetString(1), Guid.Parse(reader.GetString(2)), reader.GetInt64(3),
                    SqliteRecordingSink.ParseUtc(reader.GetString(4)), reader.GetString(5), reader.GetString(6), reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetDouble(8), reader.GetInt64(9) != 0));
            }
        }

        var events = new List<RecordedEvent>();
        using (var command = c.CreateCommand())
        {
            command.Transaction = t;
            command.CommandText = """
                SELECT at_utc, kind, text, probe, detail, evidence, interface, protocol, count, preroll FROM event
                WHERE session_id = $id ORDER BY at_utc, id;
                """;
            command.Parameters.AddWithValue("$id", key);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                events.Add(new RecordedEvent(id, SqliteRecordingSink.ParseUtc(reader.GetString(0)), reader.GetString(1), reader.GetString(2), Opt(reader, 3), Opt(reader, 4),
                    Opt(reader, 5), Opt(reader, 6), Opt(reader, 7), reader.GetInt32(8), reader.GetInt64(9) != 0));
            }
        }

        var outages = new List<RecordedOutage>();
        using (var command = c.CreateCommand())
        {
            command.Transaction = t;
            command.CommandText = """
                SELECT start_utc, end_utc, kind, end_kind, end_reason, start_observed, interface, evidence FROM outage
                WHERE session_id = $id ORDER BY start_utc;
                """;
            command.Parameters.AddWithValue("$id", key);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                outages.Add(new RecordedOutage(id, SqliteRecordingSink.ParseUtc(reader.GetString(0)), reader.IsDBNull(1) ? null : SqliteRecordingSink.ParseUtc(reader.GetString(1)),
                    reader.GetString(2), reader.GetString(3), Opt(reader, 4), reader.GetInt64(5) != 0, reader.GetString(6), reader.GetString(7)));
            }
        }

        var gaps = new List<RecordingGap>();
        using (var command = c.CreateCommand())
        {
            command.Transaction = t;
            command.CommandText = "SELECT from_utc, to_utc, items, reason FROM gap WHERE session_id = $id ORDER BY from_utc;";
            command.Parameters.AddWithValue("$id", key);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                gaps.Add(new RecordingGap(id, SqliteRecordingSink.ParseUtc(reader.GetString(0)), SqliteRecordingSink.ParseUtc(reader.GetString(1)), reader.GetInt64(2), reader.GetString(3)));
            }
        }

        return new RecordedSessionData(session, measurements, events, outages, gaps, DateTimeOffset.UtcNow)
        {
            Truncated = truncated,
            StoredMeasurements = session.Measurements,
        };
    }

    private static string? Opt(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
}
