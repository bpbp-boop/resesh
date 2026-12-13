using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Resesh.Core.Models;
using Resesh.Core.Storage;

namespace Resesh.Core.History;

/// <summary>Everything the history view needs before its first search: how many commands
/// are kept, which sessions they came from, and how many ran on each local day.</summary>
public sealed record CommandHistorySummary(
    int Count,
    IReadOnlyList<(Guid Id, string Name, string Target)> Sessions,
    IReadOnlyDictionary<DateOnly, int> CommandsPerDay);

/// <summary>
/// Command history in one SQLite database (<c>history.db</c>). A trigram FTS5 index over
/// the command, output, session, target, and folder answers any-substring searches without
/// loading history into memory; triggers keep it in step with the entry table. Deleted
/// rows are overwritten on disk (secure_delete) and the index is re-merged afterwards so
/// removed text does not linger in old index segments. Monthly <c>*.jsonl</c> files from
/// the first version of this store are imported once and then deleted. Operations are serialized
/// through connection disposal so clearing history cannot remove a database still in use.
/// </summary>
public sealed class CommandHistoryStore
{
    private const int SchemaVersion = 2;

    /// <summary>The trigram tokenizer needs at least three characters. Shorter terms are
    /// matched with a scan instead.</summary>
    private const int MinimumIndexedTermLength = 3;

    private static readonly JsonSerializerOptions LegacyJsonOptions = CoreJson.With(new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { CamelCaseEnumConverter.Instance },
    });

    private readonly string _directory;
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _gate = new();
    private bool _initialized;
    private long _generation;

    /// <summary>Capture before dispatching a completed command. Clear invalidates writes
    /// still queued on either the UI thread or a worker.</summary>
    public long Generation => Interlocked.Read(ref _generation);

    /// <summary>Raised after entries are added, deleted, or cleared. May run on any thread.</summary>
    public event Action? Changed;

    public CommandHistoryStore(string directory, Func<DateTimeOffset>? clock = null)
    {
        _directory = directory;
        _databasePath = Path.Combine(directory, "history.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            DefaultTimeout = 30,
        }.ToString();
        _clock = clock ?? (() => DateTimeOffset.Now);
    }

    public static string DefaultDirectory =>
        AppDataPaths.Local("history");

    public string Directory => _directory;

    /// <summary>Failures a caller should report rather than crash on: the disk, permissions,
    /// a damaged database, or history written by a newer version.</summary>
    public static bool IsStorageFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or InvalidDataException or SqliteException;

    public void Append(CommandHistoryEntry entry) => Append(entry, Generation);

    public void Append(CommandHistoryEntry entry, long generation)
    {
        ArgumentNullException.ThrowIfNull(entry);
        entry = entry.Normalized();
        if (entry.Command.Length == 0)
            return;

        lock (_gate)
        {
            if (generation != _generation)
                return;
            using var connection = Open();
            using var command = connection.CreateCommand();
            Insert(command, entry);
        }
        Changed?.Invoke();
    }

    /// <summary>Counts, sessions, and busy days, for filters and the calendar.</summary>
    public CommandHistorySummary Summary()
    {
        lock (_gate)
        {
            using var connection = OpenExisting();
            if (connection is null)
                return new CommandHistorySummary(0, [], new Dictionary<DateOnly, int>());

            using var count = connection.CreateCommand();
            count.CommandText = "SELECT count(*) FROM entry";
            var total = Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);

            var sessions = new List<(Guid, string, string)>();
            using (var query = connection.CreateCommand())
            {
                // The newest row per session carries its current name.
                query.CommandText = """
                    SELECT session_id, session_name, target FROM entry
                    WHERE id IN (SELECT max(id) FROM entry WHERE session_id IS NOT NULL GROUP BY session_id)
                    """;
                using var reader = query.ExecuteReader();
                while (reader.Read())
                {
                    if (Guid.TryParse(reader.GetString(0), out var id))
                        sessions.Add((id, reader.GetString(1), reader.GetString(2)));
                }
            }

            var days = new Dictionary<DateOnly, int>();
            using (var query = connection.CreateCommand())
            {
                query.CommandText = "SELECT started_at FROM entry";
                using var reader = query.ExecuteReader();
                while (reader.Read())
                {
                    var day = DateOnly.FromDateTime(
                        DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)).ToLocalTime().DateTime);
                    days[day] = days.GetValueOrDefault(day) + 1;
                }
            }
            return new CommandHistorySummary(total, sessions, days);
        }
    }

    /// <summary>Matching entries, most recently recorded first. Terms of three or more characters use the
    /// full-text index; shorter terms and the host:/in: filters scan.</summary>
    public CommandHistoryResults Search(
        CommandHistoryQuery query,
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parsed = CommandHistorySearch.Parse(query.Text);
        lock (_gate)
        {
            using var connection = OpenExisting();
            if (connection is null)
                return new CommandHistoryResults([], 0, parsed.Terms);

            var where = new List<string>();
            var parameters = new List<SqliteParameter>();
            string Parameter(object value)
            {
                var name = "$p" + parameters.Count.ToString(CultureInfo.InvariantCulture);
                parameters.Add(new SqliteParameter(name, value));
                return name;
            }

            var status = parsed.Status != CommandHistoryStatus.Any ? parsed.Status : query.Status;
            if (status == CommandHistoryStatus.Failed)
                where.Add("e.exit_code IS NOT NULL AND e.exit_code <> 0");
            else if (status == CommandHistoryStatus.Succeeded)
                where.Add("e.exit_code = 0");
            if (parsed.ExitCode is { } exit)
                where.Add($"e.exit_code = {Parameter(exit)}");
            if (query.SessionId is { } sessionId)
                where.Add($"e.session_id = {Parameter(sessionId.ToString("D"))}");
            if (query.Since is { } since)
                where.Add($"e.started_at >= {Parameter(since.ToUnixTimeMilliseconds())}");
            if (query.Until is { } until)
                where.Add($"e.started_at < {Parameter(until.ToUnixTimeMilliseconds())}");
            // Rows keep the session name they were recorded under; a session renamed since
            // also matches by its current name, which only the caller knows.
            string OrRenamed(string text)
            {
                var ids = query.SessionsNamedLike(text);
                return ids.Count == 0
                    ? ""
                    : $" OR e.session_id IN ({string.Join(", ", ids.Select(id => Parameter(id.ToString("D"))))})";
            }

            foreach (var host in parsed.Hosts)
            {
                var value = Parameter(host);
                where.Add($"({Contains("e.session_name", value)} OR {Contains("e.target", value)}{OrRenamed(host)})");
            }
            foreach (var directory in parsed.Directories)
                where.Add(Contains("e.directory", Parameter(directory)));

            var searchedColumns = query.SearchOutput
                ? new[] { "command", "output", "session_name", "target", "directory" }
                : new[] { "command", "session_name", "target", "directory" };
            var indexed = new List<string>();
            foreach (var term in parsed.Terms)
            {
                var renamed = OrRenamed(term);
                if (term.Length >= MinimumIndexedTermLength)
                {
                    var expression = $"{{{string.Join(' ', searchedColumns)}}} : \"{term.Replace("\"", "\"\"")}\"";
                    if (renamed.Length == 0)
                        indexed.Add(expression);
                    else
                        where.Add($"(e.id IN (SELECT rowid FROM entry_fts WHERE entry_fts MATCH {Parameter(expression)}){renamed})");
                }
                else
                {
                    var value = Parameter(term);
                    where.Add("(" + string.Join(" OR ", searchedColumns.Select(column => Contains("e." + column, value))) + renamed + ")");
                }
            }

            // Newest first means most recently recorded: rowid order, which the full-text index
            // returns natively, so a LIMIT stops early instead of sorting every match.
            var from = "entry e";
            var order = "e.id DESC";
            var countSql = "";
            if (indexed.Count > 0)
            {
                var match = Parameter(string.Join(" AND ", indexed));
                // Without other filters the index alone can count, with no row lookups.
                if (where.Count == 0)
                    countSql = $"SELECT count(*) FROM entry_fts WHERE entry_fts MATCH {match}";
                from = "entry_fts f JOIN entry e ON e.id = f.rowid";
                order = "f.rowid DESC";
                where.Insert(0, $"entry_fts MATCH {match}");
            }
            var whereClause = where.Count == 0 ? "" : "WHERE " + string.Join(" AND ", where);
            if (countSql.Length == 0)
                countSql = $"SELECT count(*) FROM {from} {whereClause}";

            cancellationToken.ThrowIfCancellationRequested();
            using var count = connection.CreateCommand();
            count.CommandText = countSql;
            count.Parameters.AddRange(parameters.Select(Clone));
            var total = Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);

            var hits = new List<CommandHistoryHit>(Math.Min(total, limit));
            if (total > 0 && limit > 0)
            {
                using var select = connection.CreateCommand();
                select.CommandText = $"SELECT {EntryColumns("e")} FROM {from} {whereClause} ORDER BY {order} LIMIT {limit}";
                select.Parameters.AddRange(parameters.Select(Clone));
                using var reader = select.ExecuteReader();
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    hits.Add(CommandHistorySearch.CreateHit(ReadEntry(reader), parsed.Terms, query.SearchOutput));
                }
            }
            return new CommandHistoryResults(hits, total, parsed.Terms);
        }
    }

    /// <summary>A bounded window of runs around the selection, newest first. A saved
    /// session may have been repointed since this command ran, so also match its target.</summary>
    public IReadOnlyList<CommandHistoryEntry> Runs(CommandHistoryEntry entry, int limit = 50)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_gate)
        {
            using var connection = OpenExisting();
            if (connection is null)
                return [];
            if (limit <= 0)
                return [];
            using var command = connection.CreateCommand();
            // Walk the runs index from the anchor. When there are fewer newer runs
            // than half a window, start at the newest and fill with older ones.
            command.CommandText = $"""
                WITH anchor AS (SELECT id FROM entry WHERE uid = $uid)
                SELECT {EntryColumns("e")} FROM entry e
                WHERE e.host_key = $host AND e.command_key = $command AND e.target = $target AND e.kind = $kind
                  AND EXISTS (SELECT 1 FROM anchor)
                  AND e.id <= coalesce((
                      SELECT id FROM entry
                      WHERE host_key = $host AND command_key = $command AND target = $target AND kind = $kind
                        AND id >= (SELECT id FROM anchor)
                      ORDER BY id LIMIT 1 OFFSET $ahead
                  ), 9223372036854775807)
                ORDER BY e.id DESC LIMIT $limit
                """;
            command.Parameters.AddWithValue("$uid", entry.Id);
            command.Parameters.AddWithValue("$target", entry.Target);
            command.Parameters.AddWithValue("$kind", entry.Kind.ToString().ToLowerInvariant());
            command.Parameters.AddWithValue("$ahead", limit / 2);
            command.Parameters.AddWithValue("$host", entry.HostKey);
            command.Parameters.AddWithValue("$command", entry.CommandKey);
            command.Parameters.AddWithValue("$limit", limit);
            return ReadAll(command);
        }
    }

    /// <summary>The run of the same command on the same host recorded just before this one.</summary>
    public CommandHistoryEntry? PreviousRun(CommandHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_gate)
        {
            using var connection = OpenExisting();
            if (connection is null)
                return null;
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT {EntryColumns("e")} FROM entry e
                WHERE e.host_key = $host AND e.command_key = $command
                  AND e.target = $target AND e.kind = $kind
                  AND e.id < (SELECT id FROM entry WHERE uid = $uid)
                ORDER BY e.id DESC LIMIT 1
                """;
            command.Parameters.AddWithValue("$host", entry.HostKey);
            command.Parameters.AddWithValue("$command", entry.CommandKey);
            command.Parameters.AddWithValue("$uid", entry.Id);
            command.Parameters.AddWithValue("$target", entry.Target);
            command.Parameters.AddWithValue("$kind", entry.Kind.ToString().ToLowerInvariant());
            return ReadAll(command).FirstOrDefault();
        }
    }

    private static List<CommandHistoryEntry> ReadAll(SqliteCommand command)
    {
        var entries = new List<CommandHistoryEntry>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            entries.Add(ReadEntry(reader));
        return entries;
    }

    /// <summary>Removes entries by id. Returns how many were removed.</summary>
    public int Delete(IEnumerable<string> ids)
    {
        var list = ids.Distinct(StringComparer.Ordinal).ToList();
        if (list.Count == 0)
            return 0;
        var removed = 0;
        lock (_gate)
        {
            using var connection = OpenExisting();
            if (connection is null)
                return 0;
            using (var transaction = connection.BeginTransaction())
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM entry WHERE uid = $uid";
                var uid = command.Parameters.Add("$uid", SqliteType.Text);
                foreach (var id in list)
                {
                    uid.Value = id;
                    removed += command.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            if (removed > 0)
                Scrub(connection);
        }
        if (removed > 0)
            Changed?.Invoke();
        return removed;
    }

    /// <summary>Deletes the whole history, database files included.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            Interlocked.Increment(ref _generation);
            using (var pool = new SqliteConnection(_connectionString))
                SqliteConnection.ClearPool(pool);
            _initialized = false;
            if (System.IO.Directory.Exists(_directory))
            {
                foreach (var file in System.IO.Directory.EnumerateFiles(_directory, "history.db*")
                    .Concat(System.IO.Directory.EnumerateFiles(_directory, "*.jsonl*")).ToList())
                    File.Delete(file);
            }
        }
        Changed?.Invoke();
    }

    /// <summary>Deletes entries that started more than <paramref name="retentionDays"/> ago.
    /// Returns whether anything was deleted.</summary>
    public bool Prune(int retentionDays)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retentionDays, 1);
        var cutoff = _clock().AddDays(-retentionDays).ToUnixTimeMilliseconds();
        int removed;
        lock (_gate)
        {
            using var connection = OpenExisting();
            if (connection is null)
                return false;
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "DELETE FROM entry WHERE started_at < $cutoff";
                command.Parameters.AddWithValue("$cutoff", cutoff);
                removed = command.ExecuteNonQuery();
            }
            if (removed > 0)
                Scrub(connection);
        }
        if (removed > 0)
            Changed?.Invoke();
        return removed > 0;
    }

    /// <summary>Total size of the history files on disk, in bytes.</summary>
    public long SizeOnDisk()
    {
        lock (_gate)
        {
            if (!System.IO.Directory.Exists(_directory))
                return 0;
            return System.IO.Directory.EnumerateFiles(_directory, "history.db*")
                .Concat(System.IO.Directory.EnumerateFiles(_directory, "*.jsonl"))
                .Sum(file => new FileInfo(file).Length);
        }
    }

    /// <summary>Every entry, in the order recorded. For tests and diagnostics; the view searches instead.</summary>
    internal IReadOnlyList<CommandHistoryEntry> Snapshot()
    {
        lock (_gate)
        {
            using var connection = OpenExisting();
            if (connection is null)
                return [];
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {EntryColumns("e")} FROM entry e ORDER BY e.id";
            using var reader = command.ExecuteReader();
            var entries = new List<CommandHistoryEntry>();
            while (reader.Read())
                entries.Add(ReadEntry(reader));
            return entries;
        }
    }

    // ---- connection and schema ----

    /// <summary>Opens the database, creating it (and importing legacy files) on first use.</summary>
    private SqliteConnection Open()
    {
        lock (_gate)
        {
            if (!_initialized)
            {
                System.IO.Directory.CreateDirectory(_directory);
                using var setup = Connect();
                CreateSchema(setup);
                ImportLegacyFiles(setup);
                _initialized = true;
            }
        }
        return Connect();
    }

    /// <summary>Opens the database only if history exists, so reads never create files.</summary>
    private SqliteConnection? OpenExisting()
    {
        if (!_initialized && !File.Exists(_databasePath) && !HasLegacyFiles())
            return null;
        return Open();
    }

    private SqliteConnection Connect()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            using var pragmas = connection.CreateCommand();
            // secure_delete overwrites removed rows, so deleted history does not stay readable
            // in free pages. WAL keeps committed writes separate until the next checkpoint.
            pragmas.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA secure_delete=ON;";
            pragmas.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void CreateSchema(SqliteConnection connection)
    {
        using var version = connection.CreateCommand();
        version.CommandText = "PRAGMA user_version";
        var current = Convert.ToInt32(version.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (current == SchemaVersion)
            return;
        if (current > SchemaVersion)
            throw new InvalidDataException("Command history was written by a newer version of resesh.");

        using var transaction = connection.BeginTransaction();
        if (current == 0)
            CreateVersion1(connection, transaction);
        if (current <= 1)
            MigrateToVersion2(connection, transaction);
        transaction.Commit();
    }

    private static void CreateVersion1(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var create = connection.CreateCommand();
        create.Transaction = transaction;
        create.CommandText = """
            CREATE TABLE entry (
                id INTEGER PRIMARY KEY,
                uid TEXT NOT NULL UNIQUE,
                session_id TEXT,
                session_name TEXT NOT NULL,
                kind TEXT NOT NULL,
                target TEXT NOT NULL,
                directory TEXT,
                command TEXT NOT NULL,
                exit_code INTEGER,
                started_at INTEGER NOT NULL,
                offset_minutes INTEGER NOT NULL,
                ended_at INTEGER,
                output TEXT NOT NULL,
                output_truncated INTEGER NOT NULL,
                output_lost INTEGER NOT NULL,
                exact INTEGER NOT NULL
            );
            CREATE INDEX entry_started ON entry(started_at);
            CREATE INDEX entry_session ON entry(session_id, started_at);
            CREATE VIRTUAL TABLE entry_fts USING fts5(
                command, output, session_name, target, directory,
                content='entry', content_rowid='id', tokenize='trigram');
            CREATE TRIGGER entry_ai AFTER INSERT ON entry BEGIN
                INSERT INTO entry_fts(rowid, command, output, session_name, target, directory)
                VALUES (new.id, new.command, new.output, new.session_name, new.target, new.directory);
            END;
            CREATE TRIGGER entry_ad AFTER DELETE ON entry BEGIN
                INSERT INTO entry_fts(entry_fts, rowid, command, output, session_name, target, directory)
                VALUES ('delete', old.id, old.command, old.output, old.session_name, old.target, old.directory);
            END;
            CREATE TRIGGER entry_au AFTER UPDATE ON entry BEGIN
                INSERT INTO entry_fts(entry_fts, rowid, command, output, session_name, target, directory)
                VALUES ('delete', old.id, old.command, old.output, old.session_name, old.target, old.directory);
                INSERT INTO entry_fts(rowid, command, output, session_name, target, directory)
                VALUES (new.id, new.command, new.output, new.session_name, new.target, new.directory);
            END;
            PRAGMA user_version = 1;
            """;
        create.ExecuteNonQuery();
    }

    /// <summary>Version 2 adds the keys that find earlier runs of a command on a host.
    /// The update trigger is narrowed to indexed columns so filling the keys does not
    /// rebuild the full-text index.</summary>
    private static void MigrateToVersion2(SqliteConnection connection, SqliteTransaction transaction)
    {
        using (var alter = connection.CreateCommand())
        {
            alter.Transaction = transaction;
            alter.CommandText = """
                ALTER TABLE entry ADD COLUMN host_key TEXT NOT NULL DEFAULT '';
                ALTER TABLE entry ADD COLUMN command_key TEXT NOT NULL DEFAULT '';
                DROP TRIGGER entry_au;
                CREATE TRIGGER entry_au AFTER UPDATE OF command, output, session_name, target, directory ON entry BEGIN
                    INSERT INTO entry_fts(entry_fts, rowid, command, output, session_name, target, directory)
                    VALUES ('delete', old.id, old.command, old.output, old.session_name, old.target, old.directory);
                    INSERT INTO entry_fts(rowid, command, output, session_name, target, directory)
                    VALUES (new.id, new.command, new.output, new.session_name, new.target, new.directory);
                END;
                """;
            alter.ExecuteNonQuery();
        }

        var keys = new List<(long Id, string Host, string Command)>();
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT id, session_id, target, command FROM entry";
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                var entry = new CommandHistoryEntry
                {
                    SessionId = reader.IsDBNull(1) ? null : Guid.Parse(reader.GetString(1)),
                    Target = reader.GetString(2),
                    Command = reader.GetString(3),
                };
                keys.Add((reader.GetInt64(0), entry.HostKey, entry.CommandKey));
            }
        }
        using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE entry SET host_key = $host, command_key = $command WHERE id = $id";
            var host = update.Parameters.Add("$host", SqliteType.Text);
            var command = update.Parameters.Add("$command", SqliteType.Text);
            var id = update.Parameters.Add("$id", SqliteType.Integer);
            foreach (var key in keys)
            {
                host.Value = key.Host;
                command.Value = key.Command;
                id.Value = key.Id;
                update.ExecuteNonQuery();
            }
        }
        using var finish = connection.CreateCommand();
        finish.Transaction = transaction;
        finish.CommandText = """
            CREATE INDEX entry_runs ON entry(host_key, command_key, id);
            PRAGMA user_version = 2;
            """;
        finish.ExecuteNonQuery();
    }

    /// <summary>After deletes: merge the index so removed text leaves old segments, and
    /// fold the write-ahead log into the database so it holds no deleted pages either.</summary>
    private static void Scrub(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO entry_fts(entry_fts) VALUES('optimize'); PRAGMA wal_checkpoint(TRUNCATE);";
        command.ExecuteNonQuery();
    }

    // ---- rows ----

    private static string EntryColumns(string alias) =>
        string.Join(", ", new[]
        {
            "uid", "session_id", "session_name", "kind", "target", "directory", "command", "exit_code",
            "started_at", "offset_minutes", "ended_at", "output", "output_truncated", "output_lost", "exact",
        }.Select(column => alias + "." + column));

    private static void Insert(SqliteCommand command, CommandHistoryEntry entry)
    {
        command.CommandText = """
            INSERT OR IGNORE INTO entry (uid, session_id, session_name, kind, target, directory, command, exit_code,
                started_at, offset_minutes, ended_at, output, output_truncated, output_lost, exact, host_key, command_key)
            VALUES ($uid, $session_id, $session_name, $kind, $target, $directory, $command, $exit_code,
                $started_at, $offset_minutes, $ended_at, $output, $output_truncated, $output_lost, $exact, $host_key, $command_key)
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$uid", entry.Id);
        command.Parameters.AddWithValue("$session_id", (object?)entry.SessionId?.ToString("D") ?? DBNull.Value);
        command.Parameters.AddWithValue("$session_name", entry.SessionName);
        command.Parameters.AddWithValue("$kind", entry.Kind.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("$target", entry.Target);
        command.Parameters.AddWithValue("$directory", (object?)entry.WorkingDirectory ?? DBNull.Value);
        command.Parameters.AddWithValue("$command", entry.Command);
        command.Parameters.AddWithValue("$exit_code", (object?)entry.ExitCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$started_at", entry.StartedAt.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$offset_minutes", (int)entry.StartedAt.Offset.TotalMinutes);
        command.Parameters.AddWithValue("$ended_at", (object?)entry.EndedAt?.ToUnixTimeMilliseconds() ?? DBNull.Value);
        command.Parameters.AddWithValue("$output", entry.Output);
        command.Parameters.AddWithValue("$output_truncated", entry.OutputTruncated);
        command.Parameters.AddWithValue("$output_lost", entry.OutputLost);
        command.Parameters.AddWithValue("$exact", entry.Exact);
        command.Parameters.AddWithValue("$host_key", entry.HostKey);
        command.Parameters.AddWithValue("$command_key", entry.CommandKey);
        command.ExecuteNonQuery();
    }

    private static CommandHistoryEntry ReadEntry(SqliteDataReader reader)
    {
        var offset = TimeSpan.FromMinutes(reader.GetInt32(9));
        DateTimeOffset At(long unixMs) => DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToOffset(offset);
        return new CommandHistoryEntry
        {
            Id = reader.GetString(0),
            SessionId = reader.IsDBNull(1) ? null : Guid.Parse(reader.GetString(1)),
            SessionName = reader.GetString(2),
            Kind = Enum.TryParse<SessionKind>(reader.GetString(3), ignoreCase: true, out var kind) ? kind : SessionKind.Ssh,
            Target = reader.GetString(4),
            WorkingDirectory = reader.IsDBNull(5) ? null : reader.GetString(5),
            Command = reader.GetString(6),
            ExitCode = reader.IsDBNull(7) ? null : reader.GetInt32(7),
            StartedAt = At(reader.GetInt64(8)),
            EndedAt = reader.IsDBNull(10) ? null : At(reader.GetInt64(10)),
            Output = reader.GetString(11),
            OutputTruncated = reader.GetBoolean(12),
            OutputLost = reader.GetBoolean(13),
            Exact = reader.GetBoolean(14),
        };
    }

    /// <summary>Case-insensitive substring test for short terms and filters. SQLite's lower()
    /// folds ASCII only; the full-text index handles longer terms with Unicode folding.</summary>
    private static string Contains(string column, string parameter) =>
        $"instr(lower(coalesce({column}, '')), lower({parameter})) > 0";

    private static SqliteParameter Clone(SqliteParameter parameter) => new(parameter.ParameterName, parameter.Value);

    // ---- one-time import of the JSON-lines store ----

    private bool HasLegacyFiles() =>
        System.IO.Directory.Exists(_directory) && LegacyFiles().Any();

    private IEnumerable<string> LegacyFiles() =>
        System.IO.Directory.EnumerateFiles(_directory, "*.jsonl")
            .Where(file => DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _));

    /// <summary>Moves monthly JSON-lines files into the database, then deletes them. Damaged
    /// lines (a torn write) are skipped; ids make a repeated import harmless. A file with a
    /// line that did not parse is copied aside first, so whatever it held is not lost with
    /// it; one that cannot be copied aside is kept, and imported again next time.</summary>
    private void ImportLegacyFiles(SqliteConnection connection)
    {
        var files = LegacyFiles().ToList();
        if (files.Count == 0)
            return;
        var damaged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using (var transaction = connection.BeginTransaction())
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            foreach (var file in files)
            {
                foreach (var line in File.ReadLines(file, Encoding.UTF8))
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;
                    CommandHistoryEntry? entry;
                    try
                    {
                        entry = JsonSerializer.Deserialize(line, LegacyJsonOptions.Info<CommandHistoryEntry>());
                    }
                    catch (JsonException)
                    {
                        damaged.Add(file);
                        continue;
                    }
                    if (entry is { Command.Length: > 0 })
                        Insert(command, entry.Normalized());
                }
            }
            transaction.Commit();
        }
        foreach (var file in files)
        {
            if (!damaged.Contains(file) || AtomicFile.TryQuarantine(file) is not null)
                File.Delete(file);
        }
    }
}
