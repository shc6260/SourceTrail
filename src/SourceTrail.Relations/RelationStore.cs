using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SourceTrail.Relations;

/// <summary>
/// SQLite relation store. Declarations, relations, evidence spans, file hashes, analysis status and
/// generations live in separate tables. A generation becomes visible only when its write transaction commits.
/// </summary>
internal static class RelationStore
{
    // 2: keys and file paths of relation/dependency rows are interned (node/path ids); *_v views expose them as text.
    public const int SchemaVersion = 2;

    private const string Schema = """
        CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE generation(id INTEGER PRIMARY KEY, kind TEXT NOT NULL, state TEXT NOT NULL, started_utc TEXT NOT NULL,
            completed_utc TEXT, extractor_version TEXT NOT NULL, toolchain TEXT NOT NULL, scope_json TEXT, stats_json TEXT, error TEXT);
        CREATE TABLE project(path TEXT PRIMARY KEY, name TEXT NOT NULL, assembly TEXT NOT NULL, fingerprint TEXT NOT NULL,
            references_json TEXT NOT NULL, generation INTEGER NOT NULL);
        CREATE TABLE content(hash TEXT PRIMARY KEY, kind TEXT NOT NULL, data BLOB NOT NULL);
        CREATE TABLE file(path TEXT PRIMARY KEY, kind TEXT NOT NULL, project TEXT, content_hash TEXT NOT NULL,
            status TEXT NOT NULL, diagnostics_json TEXT NOT NULL, generation INTEGER NOT NULL);
        CREATE TABLE symbol(key TEXT PRIMARY KEY, kind TEXT NOT NULL, name TEXT NOT NULL, display TEXT NOT NULL,
            container TEXT, project TEXT, is_source INTEGER NOT NULL, shape TEXT, generation INTEGER NOT NULL);
        CREATE INDEX ix_symbol_name ON symbol(name);
        CREATE INDEX ix_symbol_container ON symbol(container);
        CREATE TABLE declaration(symbol_key TEXT NOT NULL, file TEXT NOT NULL, start_line INTEGER NOT NULL, end_line INTEGER NOT NULL,
            body_start INTEGER, body_end INTEGER, PRIMARY KEY(symbol_key, file, start_line));
        CREATE INDEX ix_declaration_file ON declaration(file);
        CREATE TABLE node(id INTEGER PRIMARY KEY, key TEXT NOT NULL UNIQUE);
        CREATE TABLE path(id INTEGER PRIMARY KEY, value TEXT NOT NULL UNIQUE);
        CREATE TABLE relation(id INTEGER PRIMARY KEY, owner_id INTEGER NOT NULL, from_id INTEGER NOT NULL, to_id INTEGER,
            kind TEXT NOT NULL, execution TEXT NOT NULL, binding TEXT NOT NULL, provenance TEXT NOT NULL, target_name TEXT,
            unresolved_reason TEXT, start_line INTEGER NOT NULL, start_col INTEGER NOT NULL, end_line INTEGER NOT NULL,
            end_col INTEGER NOT NULL, stmt_start INTEGER NOT NULL, stmt_end INTEGER NOT NULL, conditions_json TEXT,
            detail TEXT, rule_file TEXT, rule_line INTEGER, generation INTEGER NOT NULL);
        CREATE INDEX ix_relation_from ON relation(from_id, kind);
        CREATE INDEX ix_relation_to ON relation(to_id, kind);
        CREATE INDEX ix_relation_owner ON relation(owner_id);
        CREATE INDEX ix_relation_unresolved ON relation(target_name) WHERE to_id IS NULL;
        CREATE VIEW relation_v AS
            SELECT r.id, o.value AS owner_file, f.key AS from_key, t.key AS to_key, r.kind, r.execution, r.binding, r.provenance,
                   r.target_name, r.unresolved_reason, r.start_line, r.start_col, r.end_line, r.end_col, r.stmt_start, r.stmt_end,
                   ifnull(r.conditions_json, '[]') AS conditions_json, r.detail, r.rule_file, r.rule_line, r.generation
            FROM relation r JOIN path o ON o.id = r.owner_id JOIN node f ON f.id = r.from_id LEFT JOIN node t ON t.id = r.to_id;
        CREATE TABLE relation_candidate(relation_id INTEGER NOT NULL, symbol_key TEXT NOT NULL, source TEXT NOT NULL);
        CREATE INDEX ix_candidate_relation ON relation_candidate(relation_id);
        CREATE INDEX ix_candidate_symbol ON relation_candidate(symbol_key);
        CREATE TABLE dep_symbol(file_id INTEGER NOT NULL, key_id INTEGER NOT NULL, PRIMARY KEY(file_id, key_id)) WITHOUT ROWID;
        CREATE INDEX ix_dep_symbol_key ON dep_symbol(key_id);
        CREATE VIEW dep_symbol_v AS SELECT p.value AS file, n.key AS key FROM dep_symbol d JOIN path p ON p.id = d.file_id JOIN node n ON n.id = d.key_id;
        CREATE TABLE dep_name(file_id INTEGER NOT NULL, name TEXT NOT NULL, PRIMARY KEY(file_id, name)) WITHOUT ROWID;
        CREATE INDEX ix_dep_name_name ON dep_name(name);
        CREATE VIEW dep_name_v AS SELECT p.value AS file, d.name AS name FROM dep_name d JOIN path p ON p.id = d.file_id;
        CREATE TABLE dep_file(file TEXT NOT NULL, depends_on TEXT NOT NULL, rule TEXT NOT NULL, PRIMARY KEY(file, depends_on, rule));
        CREATE INDEX ix_dep_file_target ON dep_file(depends_on);
        """;

    public static SqliteConnection Connect(string path, bool readOnly)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            // Readers use ReadWrite (never Create) so WAL shared-memory files work without a concurrent writer.
            Mode = readOnly ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 30
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        return connection;
    }

    /// <summary>Opens an existing index for reading. Missing, corrupt or incompatible stores throw; they never read as empty.</summary>
    public static SqliteConnection OpenForRead(string path)
    {
        if (!File.Exists(path)) throw new RelationIndexUnavailableException("NotBuilt");
        SqliteConnection? connection = null;
        try
        {
            connection = Connect(path, readOnly: true);
            // quick_check reads the whole file (about 1.5 s for a 600 MB index). Repeat it only when the database or its WAL
            // changed on disk since the last successful check; schema and meta checks always run. The last passing stamp is also
            // kept beside the database, so a restarted server does not re-read an unchanged index on its first call.
            var stamp = FileStamp(path);
            if (!ValidatedStamps.TryGetValue(path, out var validated)) validated = ReadValidatedStamp(path);
            if (validated != stamp)
            {
                Validate(connection);
                WriteValidatedStamp(path, stamp);
            }
            else
            {
                ValidatedStamps[path] = stamp;
                ValidateSchema(connection);
            }
            return connection;
        }
        catch (SqliteException ex)
        {
            connection?.Dispose();
            throw new RelationIndexUnavailableException("Corrupt: " + ex.Message, ex);
        }
        catch
        {
            connection?.Dispose();
            throw;
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> ValidatedStamps =
        new(StringComparer.OrdinalIgnoreCase);

    private static string ValidatedStampPath(string path) => path + ".validated";

    /// <summary>The stamp of the last passing quick_check written by any process, or null when absent or unreadable.</summary>
    private static string? ReadValidatedStamp(string path)
    {
        try { return File.ReadAllText(ValidatedStampPath(path)).Trim(); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static void WriteValidatedStamp(string path, string stamp)
    {
        ValidatedStamps[path] = stamp;
        try
        {
            var target = ValidatedStampPath(path);
            var temp = target + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temp, stamp);
            File.Move(temp, target, overwrite: true);
        }
        catch (IOException) { } // the in-process stamp still applies; the next process just checks again
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Tests: behave like a freshly started process (the stamp file on disk is kept).</summary>
    internal static void ForgetValidatedInProcess() => ValidatedStamps.Clear();

    private static string FileStamp(string path)
    {
        static string Of(string file)
        {
            var info = new FileInfo(file);
            return info.Exists ? info.Length + ":" + info.LastWriteTimeUtc.Ticks : "-";
        }
        // A reader's own connection creates an empty -wal and the last one to close deletes it, so an empty or missing WAL is
        // the same unchanged database. Counting it made a concurrent reader (and the next one after it) re-run quick_check.
        var wal = new FileInfo(path + "-wal");
        return Of(path) + "|" + (wal.Exists && wal.Length > 0 ? wal.Length + ":" + wal.LastWriteTimeUtc.Ticks : "-");
    }

    private static long _quickChecks;

    /// <summary>quick_check runs in this process (diagnostics: a stable index should be checked once, not per reader).</summary>
    public static long QuickChecks => Interlocked.Read(ref _quickChecks);

    public static void Validate(SqliteConnection connection)
    {
        Interlocked.Increment(ref _quickChecks);
        var check = Scalar(connection, null, "PRAGMA quick_check") as string;
        if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase))
            throw new RelationIndexUnavailableException("Corrupt: quick_check returned " + (check ?? "null"));
        ValidateSchema(connection);
    }

    private static void ValidateSchema(SqliteConnection connection)
    {
        if (Scalar(connection, null, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='meta'") is not 1L)
            throw new RelationIndexUnavailableException("Corrupt: meta table missing");
        var version = Scalar(connection, null, "SELECT value FROM meta WHERE key='schema_version'") as string;
        if (version != SchemaVersion.ToString())
            throw new RelationIndexUnavailableException($"SchemaMismatch: stored {version ?? "none"}, expected {SchemaVersion}");
    }

    public static void Create(SqliteConnection connection, string solutionPath, string extractorVersion)
    {
        Execute(connection, null, "PRAGMA journal_mode=WAL");
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, Schema);
        SetMeta(connection, transaction, "schema_version", SchemaVersion.ToString());
        SetMeta(connection, transaction, "solution_path", solutionPath);
        SetMeta(connection, transaction, "extractor_version", extractorVersion);
        SetMeta(connection, transaction, "published_generation", "0");
        transaction.Commit();
    }

    /// <summary>Indexes added after schema 2 (lookup only, no data change). Created on the next refresh of an existing store.</summary>
    public static void EnsureLookupIndexes(SqliteConnection connection) =>
        Execute(connection, null, "CREATE INDEX IF NOT EXISTS ix_symbol_container ON symbol(container)");

    public static string? GetMeta(SqliteConnection connection, SqliteTransaction? transaction, string key) =>
        Scalar(connection, transaction, "SELECT value FROM meta WHERE key=$k", ("$k", key)) as string;

    public static void SetMeta(SqliteConnection connection, SqliteTransaction? transaction, string key, string value) =>
        Execute(connection, transaction, "INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
            ("$k", key), ("$v", value));

    public static long PublishedGeneration(SqliteConnection connection, SqliteTransaction? transaction) =>
        long.Parse(GetMeta(connection, transaction, "published_generation") ?? "0");

    public static byte[] Compress(string text)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest))
            gzip.Write(Encoding.UTF8.GetBytes(text));
        return output.ToArray();
    }

    public static string Decompress(byte[] data)
    {
        using var input = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using var reader = new StreamReader(input, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public static string ToJson<T>(T value) => JsonSerializer.Serialize(value);
    public static T FromJson<T>(string json) => JsonSerializer.Deserialize<T>(json)!;

    public static object? Scalar(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        return command.ExecuteScalar();
    }

    public static int Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }

    public static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    public static List<T> Query<T>(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        Func<SqliteDataReader, T> map, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        using var reader = command.ExecuteReader();
        var items = new List<T>();
        while (reader.Read()) items.Add(map(reader));
        return items;
    }

    public static string[] JsonArray(this SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? [] : FromJson<string[]>(reader.GetString(ordinal));

    public static string? NullableString(this SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    public static int? NullableInt(this SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
}

/// <summary>
/// Writes inside one transaction with reused prepared commands, and interns keys/paths to node/path ids.
/// One instance per write transaction; its caches are only valid inside that transaction.
/// </summary>
internal sealed class StoreWriter(SqliteConnection connection, SqliteTransaction transaction) : IDisposable
{
    private readonly Dictionary<string, SqliteCommand> _commands = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _paths = new(StringComparer.Ordinal);

    public SqliteConnection Connection => connection;
    public SqliteTransaction Transaction => transaction;

    public int Execute(string sql, params (string Name, object? Value)[] parameters) => Prepared(sql, parameters).ExecuteNonQuery();

    public object? Scalar(string sql, params (string Name, object? Value)[] parameters) => Prepared(sql, parameters).ExecuteScalar();

    public long NodeId(string key) => Intern(_nodes, key, "INSERT OR IGNORE INTO node(key) VALUES($v)", "SELECT id FROM node WHERE key=$v");

    public long PathId(string path) => Intern(_paths, path, "INSERT OR IGNORE INTO path(value) VALUES($v)", "SELECT id FROM path WHERE value=$v");

    /// <summary>Existing path id, or -1 (matches no row) without creating one.</summary>
    public long ExistingPathId(string path) =>
        _paths.TryGetValue(path, out var id) ? id : Scalar("SELECT id FROM path WHERE value=$v", ("$v", path)) is long found ? found : -1;

    /// <summary>Call after rows of node/path were deleted in this transaction.</summary>
    public void ForgetIds() { _nodes.Clear(); _paths.Clear(); }

    private long Intern(Dictionary<string, long> cache, string value, string insert, string select)
    {
        if (cache.TryGetValue(value, out var id)) return id;
        Execute(insert, ("$v", value));
        return cache[value] = (long)Scalar(select, ("$v", value))!;
    }

    private SqliteCommand Prepared(string sql, (string Name, object? Value)[] parameters)
    {
        if (!_commands.TryGetValue(sql, out var command))
        {
            command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            foreach (var (name, _) in parameters) command.Parameters.Add(new SqliteParameter { ParameterName = name });
            _commands[sql] = command;
        }
        foreach (var (name, value) in parameters) command.Parameters[name].Value = value ?? DBNull.Value;
        return command;
    }

    public void Dispose()
    {
        foreach (var command in _commands.Values) command.Dispose();
        _commands.Clear();
    }
}
