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
        var page = RecordingQueries.List(c, t, new RecordingQuery { Limit = int.MaxValue }, version);
        var session = page.Sessions.FirstOrDefault(s => s.Id == id);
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
