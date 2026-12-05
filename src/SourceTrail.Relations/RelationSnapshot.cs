using Microsoft.Data.Sqlite;

namespace SourceTrail.Relations;

/// <summary>
/// One read transaction over the published index. Every read through this object sees the same generation,
/// so relations, declarations and stored source text in one answer always come from one snapshot.
/// </summary>
public sealed class RelationSnapshot : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction _transaction;
    private readonly Dictionary<string, SymbolRecord?> _symbols = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _contents = new(StringComparer.Ordinal);

    public long Generation { get; }
    public string GenerationState { get; }
    public string? SolutionPath { get; }

    private RelationSnapshot(SqliteConnection connection)
    {
        _connection = connection;
        _transaction = connection.BeginTransaction(deferred: true);
        Generation = RelationStore.PublishedGeneration(connection, _transaction); // first read pins the WAL snapshot
        if (Generation == 0) throw new RelationIndexUnavailableException("NeverPublished");
        GenerationState = RelationStore.Scalar(connection, _transaction, "SELECT state FROM generation WHERE id=$g", ("$g", Generation)) as string ?? "Unknown";
        SolutionPath = RelationStore.GetMeta(connection, _transaction, "solution_path");
    }

    public static RelationSnapshot Open(string databasePath)
    {
        var connection = RelationStore.OpenForRead(databasePath);
        try { return new RelationSnapshot(connection); }
        catch { connection.Dispose(); throw; }
    }

    public void Dispose()
    {
        _transaction.Dispose();
        _connection.Dispose();
    }

    public SymbolRecord? Symbol(string key)
    {
        if (_symbols.TryGetValue(key, out var cached)) return cached;
        var found = RelationStore.Query(_connection, _transaction,
            "SELECT key, kind, name, display, container, project, is_source, shape FROM symbol WHERE key=$k", MapSymbol, ("$k", key)).FirstOrDefault();
        return _symbols[key] = found;
    }

    /// <summary>Exact key, exact display, display without parameters, or simple name; SQL names via their normalized key.</summary>
    public IReadOnlyList<SymbolRecord> FindSymbols(string query)
    {
        if (Symbol(query) is { } exact) return [exact];
        var byDisplay = RelationStore.Query(_connection, _transaction,
            "SELECT key, kind, name, display, container, project, is_source, shape FROM symbol WHERE display=$q OR display LIKE $p ESCAPE '!' ORDER BY display",
            MapSymbol, ("$q", query), ("$p", query.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "(%"));
        if (byDisplay.Count > 0) return byDisplay;
        if (query.Contains('.') || query.StartsWith("usp", StringComparison.OrdinalIgnoreCase) || query.StartsWith("sql:", StringComparison.Ordinal))
            if (Symbol(query.StartsWith("sql:", StringComparison.Ordinal) ? query : SymbolKeys.SqlKey(query)) is { } sql) return [sql];
        return RelationStore.Query(_connection, _transaction,
            "SELECT key, kind, name, display, container, project, is_source, shape FROM symbol WHERE name=$q AND is_source=1 ORDER BY display",
            MapSymbol, ("$q", query));
    }

    /// <summary>
    /// Source declarations (C# only) whose simple name contains <paramref name="leaf"/> (case-insensitive), ordered by display.
    /// Callers narrow by qualified name; this is the DB counterpart of the syntax index's name scan.
    /// </summary>
    public IReadOnlyList<SymbolRecord> SourceSymbolsByName(string leaf) => RelationStore.Query(_connection, _transaction,
        "SELECT key, kind, name, display, container, project, is_source, shape FROM symbol " +
        "WHERE is_source=1 AND kind NOT IN ('SqlProcedure','SqlView','SqlFunction','WcfOperation') AND name LIKE $p ESCAPE '!' ORDER BY display",
        MapSymbol, ("$p", "%" + leaf.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%"));

    /// <summary>Symbols declared directly inside <paramref name="containerKey"/> (members of a type, all partial parts).</summary>
    public IReadOnlyList<SymbolRecord> Members(string containerKey) => RelationStore.Query(_connection, _transaction,
        "SELECT key, kind, name, display, container, project, is_source, shape FROM symbol WHERE container=$k ORDER BY display",
        MapSymbol, ("$k", containerKey));

    /// <summary>Source symbols with a declaration in <paramref name="file"/>, with that declaration.</summary>
    public IReadOnlyList<(SymbolRecord Symbol, DeclarationRecord Declaration)> DeclaredIn(string file) => RelationStore.Query(_connection, _transaction,
        "SELECT s.key, s.kind, s.name, s.display, s.container, s.project, s.is_source, s.shape, d.symbol_key, d.file, d.start_line, d.end_line, d.body_start, d.body_end " +
        "FROM declaration d JOIN symbol s ON s.key = d.symbol_key WHERE d.file=$f COLLATE NOCASE ORDER BY d.start_line",
        r => (MapSymbol(r), new DeclarationRecord(r.GetString(8), r.GetString(9), r.GetInt32(10), r.GetInt32(11), r.NullableInt(12), r.NullableInt(13))),
        ("$f", file));

    /// <summary>Hierarchy relations (Inherits, ImplementsInterface) to or from a type, without scanning its other references.</summary>
    public IReadOnlyList<RelationRecord> TypeHierarchy(string typeKey, bool incoming) => Relations(
        (incoming ? "r.to_id" : "r.from_id") + "=(SELECT id FROM node WHERE key=$k) AND r.kind IN ('Inherits','ImplementsInterface')", typeKey);

    public IReadOnlyList<DeclarationRecord> Declarations(string key) => RelationStore.Query(_connection, _transaction,
        "SELECT symbol_key, file, start_line, end_line, body_start, body_end FROM declaration WHERE symbol_key=$k ORDER BY file, start_line",
        r => new DeclarationRecord(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.NullableInt(4), r.NullableInt(5)), ("$k", key));

    public FileRecord? File(string path) => RelationStore.Query(_connection, _transaction,
        "SELECT path, kind, project, content_hash, status, diagnostics_json, generation FROM file WHERE path=$p",
        r => new FileRecord(r.GetString(0), r.GetString(1), r.NullableString(2), r.GetString(3), r.GetString(4),
            RelationStore.FromJson<string[]>(r.GetString(5)), r.GetInt64(6)), ("$p", path)).FirstOrDefault();

    public IReadOnlyList<RelationRecord> Outgoing(string key) => Relations("r.from_id=(SELECT id FROM node WHERE key=$k)", key);

    /// <summary>Relations whose bound target is the symbol, plus candidate relations that list it as a candidate.</summary>
    public IReadOnlyList<RelationRecord> Incoming(string key) =>
        Relations("r.to_id=(SELECT id FROM node WHERE key=$k) OR r.id IN (SELECT relation_id FROM relation_candidate WHERE symbol_key=$k)", key);

    /// <summary>Unresolved relations (no target, no candidate) whose written name matches. They might reach the symbol.</summary>
    public IReadOnlyList<RelationRecord> UnresolvedByName(string name) =>
        Relations("r.to_id IS NULL AND r.target_name=$k AND r.id NOT IN (SELECT relation_id FROM relation_candidate)", name);

    public string? Content(string hash)
    {
        if (_contents.TryGetValue(hash, out var cached)) return cached;
        var data = RelationStore.Scalar(_connection, _transaction, "SELECT data FROM content WHERE hash=$h", ("$h", hash)) as byte[];
        return _contents[hash] = data is null ? null : RelationStore.Decompress(data);
    }

    private List<RelationRecord> Relations(string where, string key)
    {
        var relations = RelationStore.Query(_connection, _transaction, $"""
            SELECT r.id, o.value, f.key, t.key, r.kind, r.execution, r.binding, r.provenance, r.target_name, r.unresolved_reason,
                   r.start_line, r.start_col, r.end_line, r.end_col, r.stmt_start, r.stmt_end, r.conditions_json, r.detail, r.rule_file, r.rule_line, r.generation
            FROM relation r JOIN path o ON o.id = r.owner_id JOIN node f ON f.id = r.from_id LEFT JOIN node t ON t.id = r.to_id
            WHERE {where} ORDER BY o.value, r.start_line, r.start_col, r.id
            """, r => new RelationRecord(r.GetInt64(0), r.GetString(1), r.GetString(2), r.NullableString(3), r.GetString(4), r.GetString(5),
                r.GetString(6), r.GetString(7), r.NullableString(8), r.NullableString(9),
                new SourceSpan(r.GetInt32(10), r.GetInt32(11), r.GetInt32(12), r.GetInt32(13)), r.GetInt32(14), r.GetInt32(15),
                r.JsonArray(16), r.NullableString(17), r.NullableString(18), r.NullableInt(19), [], r.GetInt64(20)),
            ("$k", key));
        for (int index = 0; index < relations.Count; index++)
        {
            var candidates = RelationStore.Query(_connection, _transaction,
                "SELECT symbol_key, source FROM relation_candidate WHERE relation_id=$r ORDER BY symbol_key",
                r => new RelationCandidate(r.GetString(0), r.GetString(1)), ("$r", relations[index].Id));
            if (candidates.Count > 0) relations[index] = relations[index] with { Candidates = candidates };
        }
        return relations;
    }

    private static SymbolRecord MapSymbol(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
        r.NullableString(4), r.NullableString(5), r.GetInt64(6) == 1, r.NullableString(7));
}
