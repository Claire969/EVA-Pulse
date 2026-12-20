using System.Globalization;
using EvaPulse.Core.Recording;
using Microsoft.Data.Sqlite;

namespace EvaPulse.Storage;

/// <summary>
/// 6.5-m4 — recordings in one local SQLite file (default <c>%LOCALAPPDATA%\Clearcomputing\EVA Pulse\Recordings\EvaPulse.recordings.db</c>).
/// Used only by <see cref="RecordingWriter"/> on its own thread. The file is created by the first Record, never before.
/// <list type="bullet">
/// <item>Schema versioned with <c>PRAGMA user_version</c>; forward-only migrations in one transaction, after a backup copy
/// (<c>.v&lt;n&gt;.bak</c>). A newer schema or a damaged file is left untouched and recording is disabled.</item>
/// <item>Measurements are stored once per physical identity (context, sequence) and attributed to each session /
/// consumer that recorded them; events, outage spans and gaps belong to their session.</item>
/// <item>Sessions still "Recording" when the file is opened were left by an ended process: marked Interrupted, with the
/// time of their last recorded item.</item>
/// <item>Times are UTC, stored as fixed-width ISO 8601 text (sortable).</item>
/// </list>
/// </summary>
public sealed class SqliteRecordingSink : IRecordingSink
{
    public const string FileName = "EvaPulse.recordings.db";

    private static readonly (int Version, string Sql)[] BuiltIn =
    [
        (1, """
            CREATE TABLE session(
                id TEXT PRIMARY KEY, name TEXT NOT NULL, module_kind TEXT NOT NULL, module_instance TEXT NOT NULL,
                schema_version INTEGER NOT NULL, start_utc TEXT NOT NULL, end_utc TEXT, state TEXT NOT NULL, end_reason TEXT,
                interface_id TEXT, interface_name TEXT, context TEXT, preroll_ms INTEGER NOT NULL DEFAULT 0,
                protected INTEGER NOT NULL DEFAULT 0, lost INTEGER NOT NULL DEFAULT 0, last_utc TEXT);
            CREATE TABLE measurement(
                id INTEGER PRIMARY KEY, context_id TEXT NOT NULL, sequence INTEGER NOT NULL, sent_utc TEXT NOT NULL,
                target TEXT NOT NULL, protocol TEXT NOT NULL, outcome TEXT NOT NULL, rtt_ms REAL,
                UNIQUE(context_id, sequence));
            CREATE TABLE session_measurement(
                session_id TEXT NOT NULL REFERENCES session(id) ON DELETE CASCADE,
                measurement_id INTEGER NOT NULL REFERENCES measurement(id),
                consumer TEXT NOT NULL, probe TEXT NOT NULL, preroll INTEGER NOT NULL,
                PRIMARY KEY(session_id, measurement_id, consumer)) WITHOUT ROWID;
            CREATE INDEX ix_session_measurement_measurement ON session_measurement(measurement_id);
            CREATE TABLE event(
                id INTEGER PRIMARY KEY, session_id TEXT NOT NULL REFERENCES session(id) ON DELETE CASCADE,
                at_utc TEXT NOT NULL, kind TEXT NOT NULL, text TEXT NOT NULL, probe TEXT, detail TEXT, evidence TEXT,
                interface TEXT, protocol TEXT, count INTEGER NOT NULL, preroll INTEGER NOT NULL);
            CREATE INDEX ix_event_session ON event(session_id, at_utc);
            CREATE TABLE outage(
                session_id TEXT NOT NULL REFERENCES session(id) ON DELETE CASCADE, start_utc TEXT NOT NULL, end_utc TEXT,
                kind TEXT NOT NULL, end_kind TEXT NOT NULL, end_reason TEXT, start_observed INTEGER NOT NULL,
                interface TEXT NOT NULL, evidence TEXT NOT NULL, PRIMARY KEY(session_id, start_utc));
            CREATE TABLE gap(
                id INTEGER PRIMARY KEY, session_id TEXT NOT NULL REFERENCES session(id) ON DELETE CASCADE,
                from_utc TEXT NOT NULL, to_utc TEXT NOT NULL, items INTEGER NOT NULL, reason TEXT NOT NULL);
            """),
        (2, """
            ALTER TABLE session ADD COLUMN origin TEXT NOT NULL DEFAULT 'local';
            ALTER TABLE session ADD COLUMN source_session_id TEXT;
            ALTER TABLE session ADD COLUMN source_app TEXT;
            ALTER TABLE session ADD COLUMN imported_utc TEXT;
            CREATE INDEX ix_session_start ON session(start_utc);
            """),
        // 6.5-m5.1: time-bounded reads of long sessions (a window is read through this index; measured in the benchmark)
        (3, """
            CREATE INDEX ix_measurement_sent ON measurement(sent_utc);
            """),
    ];

    /// <summary>Tests: the built-in migrations (e.g. to build a schema-1 database).</summary>
    internal static (int Version, string Sql)[] BuiltInMigrations => BuiltIn;

    private readonly (int Version, string Sql)[] _migrations;
    private SqliteConnection? _connection;

    public SqliteRecordingSink(string path)
        : this(path, BuiltIn)
    {
    }

    /// <summary>Tests: additional migrations (to exercise upgrade, backup and rollback).</summary>
    internal SqliteRecordingSink(string path, (int Version, string Sql)[] migrations)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Location = path;
        _migrations = migrations;
    }

    /// <summary>Default location: local (not roaming) application data, never next to the executable or in the repository.</summary>
    public static string DefaultPath(string localApplicationData) =>
        Path.Combine(localApplicationData, "Clearcomputing", "EVA Pulse", "Recordings", FileName);

    public string? Location { get; }

    public bool Exists => File.Exists(Location);

    internal int CurrentVersion => _migrations.Max(m => m.Version);

    public void Open()
    {
        var path = Location!;
        var isNew = !File.Exists(path);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            _connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private,
                Pooling = false,              // the file is released on close (removal, tests)
                DefaultTimeout = 3,           // a locked file fails fast (bounded), the writer retries once
            }.ToString());
            _connection.Open();
            Exec("PRAGMA busy_timeout = 2000;");
            Exec("PRAGMA foreign_keys = ON;");
            if (!isNew)
            {
                var check = Scalar("PRAGMA quick_check;") as string;
                if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    throw new RecordingStorageException("the recording database is damaged (quick check failed). It was left untouched.", fatal: true);
                }
            }

            var version = Convert.ToInt32(Scalar("PRAGMA user_version;"), CultureInfo.InvariantCulture);
            if (version > CurrentVersion)
            {
                throw new RecordingStorageException(
                    $"the recording database was created by a newer EVA Pulse (schema {version}, this version reads {CurrentVersion}). It was left untouched.", fatal: true);
            }

            if (isNew || version == 0)
            {
                Exec("PRAGMA auto_vacuum = INCREMENTAL;"); // before the first table: retention can give space back
            }

            Exec("PRAGMA journal_mode = WAL;");
            Exec("PRAGMA synchronous = NORMAL;");
            if (version < CurrentVersion)
            {
                Migrate(version);
            }

            Exec("""
                UPDATE session SET state = 'Interrupted', end_utc = COALESCE(last_utc, start_utc),
                    end_reason = 'interrupted: the application ended without finalizing this recording'
                WHERE state = 'Recording';
                """);
        }
        catch (SqliteException ex)
        {
            _connection?.Dispose();
            _connection = null;
            throw Translate(ex, "open");
        }
        catch (RecordingStorageException)
        {
            _connection?.Dispose();
            _connection = null;
            throw;
        }
    }

    private void Migrate(int from)
    {
        if (from > 0)
        {
            // backup before an upgrade (the copy stays next to the database; it is never deleted automatically)
            var backup = $"{Location}.v{from}.bak";
            using var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backup, Pooling = false }.ToString());
            target.Open();
            _connection!.BackupDatabase(target);
        }

        using var transaction = _connection!.BeginTransaction();
        foreach (var (version, sql) in _migrations.Where(m => m.Version > from).OrderBy(m => m.Version))
        {
            using (var command = _connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }

            using var stamp = _connection.CreateCommand();
            stamp.Transaction = transaction;
            stamp.CommandText = $"PRAGMA user_version = {version.ToString(CultureInfo.InvariantCulture)};";
            stamp.ExecuteNonQuery();
        }

        transaction.Commit(); // all or nothing: a failed step leaves the previous version intact
    }

    public void Write(IReadOnlyList<RecordingItem> batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var connection = _connection ?? throw new RecordingStorageException("the recording database is not open.", fatal: true);
        try
        {
            using var transaction = connection.BeginTransaction();
            var last = new Dictionary<Guid, DateTimeOffset>();
            foreach (var item in batch)
            {
                Write(connection, transaction, item);
                if (Time(item) is { } at && (!last.TryGetValue(item.SessionId, out var seen) || at > seen))
                {
                    last[item.SessionId] = at;
                }
            }

            foreach (var (session, at) in last)
            {
                Run(connection, transaction, "UPDATE session SET last_utc = $at WHERE id = $id AND (last_utc IS NULL OR last_utc < $at);",
                    ("$at", Utc(at)), ("$id", Id(session)));
            }

            transaction.Commit();
        }
        catch (SqliteException ex)
        {
            throw Translate(ex, "write");
        }
    }

    private static void Write(SqliteConnection c, SqliteTransaction t, RecordingItem item)
    {
        switch (item)
        {
            case RecordingBegin { Session: var s }:
                Run(c, t, """
                    INSERT INTO session(id, name, module_kind, module_instance, schema_version, start_utc, state, interface_id,
                        interface_name, context, preroll_ms, protected)
                    VALUES($id, $name, $kind, $instance, $schema, $start, 'Recording', $ifid, $ifname, $context, $preroll, $protected);
                    """,
                    ("$id", Id(s.Id)), ("$name", s.Name), ("$kind", s.ModuleKind), ("$instance", Id(s.ModuleInstanceId)),
                    ("$schema", s.SchemaVersion), ("$start", Utc(s.StartUtc)), ("$ifid", s.InterfaceId), ("$ifname", s.InterfaceName),
                    ("$context", s.Context), ("$preroll", (long)s.PreRoll.TotalMilliseconds), ("$protected", s.Protected ? 1 : 0));
                break;
            case RecordedMeasurement m:
                Run(c, t, """
                    INSERT OR IGNORE INTO measurement(context_id, sequence, sent_utc, target, protocol, outcome, rtt_ms)
                    VALUES($ctx, $seq, $sent, $target, $protocol, $outcome, $rtt);
                    INSERT OR IGNORE INTO session_measurement(session_id, measurement_id, consumer, probe, preroll)
                    SELECT $session, id, $consumer, $probe, $preroll FROM measurement WHERE context_id = $ctx AND sequence = $seq;
                    """,
                    ("$ctx", Id(m.ContextId)), ("$seq", m.Sequence), ("$sent", Utc(m.SentUtc)), ("$target", m.Target),
                    ("$protocol", m.Protocol), ("$outcome", m.Outcome), ("$rtt", m.RoundTripMs), ("$session", Id(m.SessionId)),
                    ("$consumer", m.Consumer), ("$probe", m.Probe), ("$preroll", m.PreRoll ? 1 : 0));
                break;
            case RecordedEvent e:
                Run(c, t, """
                    INSERT INTO event(session_id, at_utc, kind, text, probe, detail, evidence, interface, protocol, count, preroll)
                    VALUES($session, $at, $kind, $text, $probe, $detail, $evidence, $interface, $protocol, $count, $preroll);
                    """,
                    ("$session", Id(e.SessionId)), ("$at", Utc(e.AtUtc)), ("$kind", e.Kind), ("$text", e.Text), ("$probe", e.Probe),
                    ("$detail", e.Detail), ("$evidence", e.Evidence), ("$interface", e.Interface), ("$protocol", e.Protocol),
                    ("$count", e.Count), ("$preroll", e.PreRoll ? 1 : 0));
                break;
            case RecordedOutage o:
                Run(c, t, """
                    INSERT INTO outage(session_id, start_utc, end_utc, kind, end_kind, end_reason, start_observed, interface, evidence)
                    VALUES($session, $start, $end, $kind, $endkind, $reason, $observed, $interface, $evidence)
                    ON CONFLICT(session_id, start_utc) DO UPDATE SET end_utc = excluded.end_utc, kind = excluded.kind,
                        end_kind = excluded.end_kind, end_reason = excluded.end_reason;
                    """,
                    ("$session", Id(o.SessionId)), ("$start", Utc(o.StartUtc)), ("$end", o.EndUtc is { } spanEnd ? Utc(spanEnd) : null),
                    ("$kind", o.Kind), ("$endkind", o.EndKind), ("$reason", o.EndReason), ("$observed", o.StartObserved ? 1 : 0),
                    ("$interface", o.Interface), ("$evidence", o.Evidence));
                break;
            case RecordingGap g:
                Run(c, t, """
                    INSERT INTO gap(session_id, from_utc, to_utc, items, reason) VALUES($session, $from, $to, $items, $reason);
                    UPDATE session SET lost = lost + $items WHERE id = $session;
                    """,
                    ("$session", Id(g.SessionId)), ("$from", Utc(g.FromUtc)), ("$to", Utc(g.ToUtc)), ("$items", g.Items), ("$reason", g.Reason));
                break;
            case RecordingEnd end:
                Run(c, t, """
                    UPDATE session SET state = 'Finalized', end_utc = $end, end_reason = $reason WHERE id = $id AND state = 'Recording';
                    UPDATE outage SET end_kind = 'ObservationEnded', end_utc = $end,
                        end_reason = 'recording ended before this outage ended (end not observed)'
                    WHERE session_id = $id AND end_kind = 'Open';
                    """,
                    ("$end", Utc(end.EndUtc)), ("$reason", end.Reason), ("$id", Id(end.SessionId)));
                break;
        }
    }

    public void ApplyRetention(RecordingRetention retention, IReadOnlyCollection<Guid> active)
    {
        ArgumentNullException.ThrowIfNull(retention);
        ArgumentNullException.ThrowIfNull(active);
        var connection = _connection ?? throw new RecordingStorageException("the recording database is not open.", fatal: true);
        try
        {
            var keep = active.Select(Id).ToHashSet(StringComparer.Ordinal);
            var oldestAllowed = Utc(DateTimeOffset.UtcNow - retention.MaxAge);
            var removed = 0;
            while (removed < 1000)
            {
                var candidates = new List<(string Id, string Start)>();
                using (var query = connection.CreateCommand())
                {
                    query.CommandText = "SELECT id, COALESCE(imported_utc, start_utc) AS age FROM session WHERE state <> 'Recording' AND protected = 0 ORDER BY age;";
                    using var reader = query.ExecuteReader();
                    while (reader.Read())
                    {
                        if (!keep.Contains(reader.GetString(0)))
                        {
                            candidates.Add((reader.GetString(0), reader.GetString(1)));
                        }
                    }
                }

                var sessions = Convert.ToInt64(Scalar("SELECT COUNT(*) FROM session;"), CultureInfo.InvariantCulture);
                if (candidates.Count == 0
                    || (string.CompareOrdinal(candidates[0].Start, oldestAllowed) >= 0 && sessions <= retention.MaxSessions && UsedBytes() <= retention.MaxBytes))
                {
                    break;
                }

                using (var transaction = connection.BeginTransaction())
                {
                    Run(connection, transaction, "DELETE FROM session WHERE id = $id;", ("$id", candidates[0].Id));
                    Run(connection, transaction, "DELETE FROM measurement WHERE id NOT IN (SELECT measurement_id FROM session_measurement);");
                    transaction.Commit();
                }

                removed++;
            }

            if (removed > 0)
            {
                Exec("PRAGMA incremental_vacuum;");
            }
        }
        catch (SqliteException ex)
        {
            throw Translate(ex, "retention");
        }
    }

    public IReadOnlyList<RecordingSessionInfo> ListSessions()
    {
        var connection = _connection ?? throw new RecordingStorageException("the recording database is not open.", fatal: true);
        try
        {
            return RecordingQueries.List(connection, null, new RecordingQuery { Limit = int.MaxValue }, CurrentVersion).Sessions;
        }
        catch (SqliteException ex)
        {
            throw Translate(ex, "read");
        }
    }

    // ----- m5: explicit metadata actions --------------------------------------------------------------------------

    public RecordingActionResult Rename(Guid sessionId, string name) => Change(
        "UPDATE session SET name = $value WHERE id = $id AND state <> 'Recording';", sessionId, name, $"Renamed to “{name}”.");

    public RecordingActionResult SetProtected(Guid sessionId, bool isProtected) => Change(
        "UPDATE session SET protected = $value WHERE id = $id AND state <> 'Recording';", sessionId, isProtected ? 1 : 0,
        isProtected ? "Protected: retention will never remove this session." : "No longer protected: retention may remove it when it is the oldest.");

    public RecordingActionResult Delete(Guid sessionId)
    {
        var connection = _connection ?? throw new RecordingStorageException("the recording database is not open.", fatal: true);
        try
        {
            using var transaction = connection.BeginTransaction();
            var state = ScalarIn(connection, transaction, "SELECT state || '|' || protected FROM session WHERE id = $id;", ("$id", Id(sessionId))) as string;
            if (state is null)
            {
                return RecordingActionResult.Refused("This session no longer exists.");
            }

            if (state.StartsWith("Recording", StringComparison.Ordinal))
            {
                return RecordingActionResult.Refused("This session is still recording: stop it first.");
            }

            if (state.EndsWith("|1", StringComparison.Ordinal))
            {
                return RecordingActionResult.Refused("This session is protected: unprotect it first.");
            }

            var own = Convert.ToInt64(ScalarIn(connection, transaction, "SELECT COUNT(*) FROM session_measurement WHERE session_id = $id;", ("$id", Id(sessionId))), CultureInfo.InvariantCulture);
            Run(connection, transaction, "DELETE FROM session WHERE id = $id;", ("$id", Id(sessionId)));
            var before = Convert.ToInt64(ScalarIn(connection, transaction, "SELECT COUNT(*) FROM measurement;"), CultureInfo.InvariantCulture);
            Run(connection, transaction, "DELETE FROM measurement WHERE id NOT IN (SELECT measurement_id FROM session_measurement);");
            var removed = before - Convert.ToInt64(ScalarIn(connection, transaction, "SELECT COUNT(*) FROM measurement;"), CultureInfo.InvariantCulture);
            transaction.Commit();
            Exec("PRAGMA incremental_vacuum;");
            return RecordingActionResult.Ok(
                $"Deleted: {own} measurement attributions, its events, outages and gaps; {removed} measurements no longer used by any other session were removed"
                + (own > removed ? $", {own - removed} stay for the other sessions that share them." : "."));
        }
        catch (SqliteException ex)
        {
            throw Translate(ex, "delete");
        }
    }

    /// <summary>
    /// Imports a validated portable session in ONE transaction: new local session id, origin "imported" with the source id,
    /// application and import time, its own measurement namespace (context ids derived from the new session id, so it can
    /// never merge with live samples or another import), consumers prefixed "imported:". All or nothing.
    /// </summary>
    public RecordingActionResult Import(PortableSession session, string? sourceApp, DateTimeOffset importedUtc)
    {
        ArgumentNullException.ThrowIfNull(session);
        var connection = _connection ?? throw new RecordingStorageException("the recording database is not open.", fatal: true);
        var id = Guid.NewGuid();
        var s = session.Session;
        try
        {
            using var transaction = connection.BeginTransaction();
            Run(connection, transaction, """
                INSERT INTO session(id, name, module_kind, module_instance, schema_version, start_utc, end_utc, state, end_reason, interface_id,
                    interface_name, context, preroll_ms, protected, lost, last_utc, origin, source_session_id, source_app, imported_utc)
                VALUES($id, $name, $kind, $instance, $schema, $start, $end, $state, $reason, $ifid, $ifname, $context, $preroll, 0, 0, $end,
                    'imported', $source, $app, $imported);
                """,
                ("$id", Id(id)), ("$name", s.Name), ("$kind", s.ModuleKind), ("$instance", Id(s.ModuleInstanceId)), ("$schema", s.SchemaVersion),
                ("$start", Utc(s.StartUtc)), ("$end", s.EndUtc is { } end ? Utc(end) : null), ("$state", s.State.ToString()), ("$reason", s.EndReason),
                ("$ifid", s.InterfaceId), ("$ifname", s.InterfaceName), ("$context", s.Context), ("$preroll", (long)s.PreRoll.TotalMilliseconds),
                ("$source", Id(s.Id)), ("$app", sourceApp), ("$imported", Utc(importedUtc)));
            var contexts = new Dictionary<Guid, Guid>();
            foreach (var m in session.Measurements)
            {
                if (!contexts.TryGetValue(m.ContextId, out var local))
                {
                    local = Namespaced(id, m.ContextId);
                    contexts[m.ContextId] = local;
                }

                Write(connection, transaction, m with { SessionId = id, ContextId = local, Consumer = "imported:" + m.Consumer });
            }

            foreach (var item in session.Events.Select(e => (RecordingItem)(e with { SessionId = id }))
                         .Concat(session.Outages.Select(o => (RecordingItem)(o with { SessionId = id })))
                         .Concat(session.Gaps.Select(g => (RecordingItem)(g with { SessionId = id }))))
            {
                Write(connection, transaction, item);
            }

            transaction.Commit();
            return RecordingActionResult.Ok(
                $"Imported “{s.Name}” as a new {s.State.ToString().ToLowerInvariant()} session ({session.Measurements.Count} measurements, {session.Events.Count} events, "
                + $"{session.Outages.Count} outages, {session.Gaps.Count} gaps). Retention counts its age from today.", id);
        }
        catch (SqliteException ex)
        {
            throw Translate(ex, "import");
        }
    }

    /// <summary>A context id of an imported session, derived from the new session id: stable, and never equal to a live one.</summary>
    internal static Guid Namespaced(Guid session, Guid context)
    {
        Span<byte> input = stackalloc byte[32];
        session.TryWriteBytes(input[..16]);
        context.TryWriteBytes(input[16..]);
        var hash = System.Security.Cryptography.SHA256.HashData(input);
        return new Guid(hash.AsSpan(0, 16));
    }

    private RecordingActionResult Change(string sql, Guid sessionId, object value, string done)
    {
        var connection = _connection ?? throw new RecordingStorageException("the recording database is not open.", fatal: true);
        try
        {
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$value", value);
            command.Parameters.AddWithValue("$id", Id(sessionId));
            var changed = command.ExecuteNonQuery();
            transaction.Commit();
            return changed == 1 ? RecordingActionResult.Ok(done, sessionId) : RecordingActionResult.Refused("Not changed: the session does not exist or is still recording.");
        }
        catch (SqliteException ex)
        {
            throw Translate(ex, "update");
        }
    }

    private static object? ScalarIn(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command.ExecuteScalar();
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
    }

    private long UsedBytes()
    {
        var pages = Convert.ToInt64(Scalar("PRAGMA page_count;"), CultureInfo.InvariantCulture);
        var free = Convert.ToInt64(Scalar("PRAGMA freelist_count;"), CultureInfo.InvariantCulture);
        var size = Convert.ToInt64(Scalar("PRAGMA page_size;"), CultureInfo.InvariantCulture);
        return (pages - free) * size;
    }

    private void Exec(string sql)
    {
        using var command = _connection!.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private object? Scalar(string sql)
    {
        using var command = _connection!.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static void Run(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        command.ExecuteNonQuery();
    }

    private static DateTimeOffset? Time(RecordingItem item) => item switch
    {
        RecordedMeasurement m => m.SentUtc,
        RecordedEvent e => e.AtUtc,
        RecordedOutage o => o.EndUtc ?? o.StartUtc,
        RecordingGap g => g.ToUtc,
        _ => null,
    };

    /// <summary>Storage format of a UTC time (fixed-width ISO 8601, sortable).</summary>
    public static string Utc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Reads a stored UTC time.</summary>
    public static DateTimeOffset ParseUtc(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return TryParseFixed(value, out var parsed)
            ? parsed
            : DateTimeOffset.ParseExact(value, "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    }

    /// <summary>m5.1: fast path for the stored fixed-width form (long sessions read millions of times); anything else uses the exact parser.</summary>
    private static bool TryParseFixed(string v, out DateTimeOffset parsed)
    {
        parsed = default;
        if (v.Length != 28 || v[4] != '-' || v[7] != '-' || v[10] != 'T' || v[13] != ':' || v[16] != ':' || v[19] != '.' || v[27] != 'Z')
        {
            return false;
        }

        static int Digits(string s, int at, int count)
        {
            var n = 0;
            for (var i = at; i < at + count; i++)
            {
                var d = s[i] - '0';
                if ((uint)d > 9)
                {
                    return -1;
                }

                n = (n * 10) + d;
            }

            return n;
        }

        int year = Digits(v, 0, 4), month = Digits(v, 5, 2), day = Digits(v, 8, 2), hour = Digits(v, 11, 2), minute = Digits(v, 14, 2), second = Digits(v, 17, 2),
            fraction = Digits(v, 20, 7);
        if (year < 1 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour is < 0 or > 23 || minute is < 0 or > 59 || second is < 0 or > 59 || fraction < 0)
        {
            return false;
        }

        parsed = new DateTimeOffset(new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc).AddTicks(fraction));
        return true;
    }

    private static string Id(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);

    /// <summary>Busy / locked / full / I/O are transient (retry once, then a counted loss); damaged, newer, read-only are fatal.</summary>
    private static RecordingStorageException Translate(SqliteException ex, string operation)
    {
        var transient = ex.SqliteErrorCode is 5 or 6 or 13 or 10; // BUSY, LOCKED, FULL, IOERR
        var what = ex.SqliteErrorCode switch
        {
            5 or 6 => "the recording database is locked by another program",
            13 => "the disk is full",
            11 or 26 => "the recording database is damaged or is not an EVA Pulse database (left untouched)",
            8 => "the recording database is read-only",
            14 => "the recording database cannot be opened (folder missing or no permission)",
            _ => $"storage error {ex.SqliteErrorCode}",
        };
        return new RecordingStorageException($"{what} ({operation}).", fatal: !transient, ex);
    }
}
