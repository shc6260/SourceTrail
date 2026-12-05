using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Data.Sqlite;

namespace SourceTrail.Relations;

/// <summary>
/// Builds and incrementally refreshes the relation index. Analysis happens before any write; the new generation
/// is published by one SQLite transaction. Cancellation or failure leaves the previously published generation intact.
/// </summary>
public static class RelationIndexer
{
    public const string ExtractorVersion = "relations-semantic-3";
    private static readonly string Toolchain =
        $"Roslyn {typeof(Compilation).Assembly.GetName().Version}; .NET {Environment.Version}";

    private sealed record CurrentFile(DocumentId Id, string Path, string Hash, string Text, string Project);
    private sealed record OldFile(string Path, string Hash, string? Project, string Status);

    public static async Task<RefreshResult> RefreshAsync(RelationIndexOptions options, CancellationToken token)
    {
        try { return await RefreshCoreAsync(options, token); }
        catch (Exception ex) when (ex is not RelationIndexUnavailableException)
        {
            RecordFailure(options.DatabasePath, ex);
            throw;
        }
    }

    private static async Task<RefreshResult> RefreshCoreAsync(RelationIndexOptions options, CancellationToken token)
    {
        var total = Stopwatch.StartNew();
        var timings = new Dictionary<string, double>();
        var diagnostics = new List<string>();
        var solutionPath = Path.GetFullPath(options.SolutionPath);
        var analysisSettings = AnalysisSettingsFingerprint(options);
        var (fullReason, recovered) = PrepareStore(options.DatabasePath, solutionPath, analysisSettings);

        // 1. Load the solution with MSBuild evaluation (BuildHost). Project settings come from evaluated options.
        var watch = Stopwatch.StartNew();
        using var workspace = MSBuildWorkspace.Create();
        workspace.RegisterWorkspaceFailedHandler(e => diagnostics.Add($"Workspace {e.Diagnostic.Kind}: {e.Diagnostic.Message}"));
        var solution = await workspace.OpenSolutionAsync(solutionPath, cancellationToken: token);
        timings["workspaceOpenMs"] = watch.Elapsed.TotalMilliseconds;

        // 2. Hash every document and analyze exactly those bytes (no second read by Roslyn).
        watch.Restart();
        var current = new Dictionary<string, CurrentFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in solution.Projects.Where(project => project.Language == LanguageNames.CSharp && project.FilePath is not null))
        {
            foreach (var document in project.Documents.Where(document => document.FilePath is not null))
            {
                token.ThrowIfCancellationRequested();
                var path = Path.GetFullPath(document.FilePath!);
                if (current.ContainsKey(path)) { diagnostics.Add($"Linked file in several projects; first project used: {path}"); continue; }
                if (!File.Exists(path)) { diagnostics.Add($"Document missing on disk: {path}"); continue; }
                var bytes = await File.ReadAllBytesAsync(path, token);
                var text = SourceText.From(new MemoryStream(bytes), encoding: null, checksumAlgorithm: SourceHashAlgorithm.Sha256);
                solution = solution.WithDocumentText(document.Id, text, PreservationMode.PreserveIdentity);
                current[path] = new(document.Id, path, Convert.ToHexString(SHA256.HashData(bytes)), text.ToString(), project.FilePath!);
            }
        }
        var projectInfo = await ProjectFingerprintsAsync(solution, token);
        timings["fileHashMs"] = watch.Elapsed.TotalMilliseconds;

        // 3. Local SQL definitions (only changed files are parsed).
        watch.Restart();
        using var connection = RelationStore.Connect(options.DatabasePath, readOnly: false);
        RelationStore.EnsureLookupIndexes(connection);
        bool full = fullReason is not null;
        var oldFiles = full ? new Dictionary<string, OldFile>(StringComparer.OrdinalIgnoreCase) : ReadFiles(connection);
        var oldProjects = full ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : ReadProjects(connection);
        var sql = await ReadSqlAsync(options.SqlFolder, oldFiles, connection, full, token);
        timings["sqlReadMs"] = watch.Elapsed.TotalMilliseconds;

        // 4. Determine what must be (re)analyzed and why.
        watch.Restart();
        var reasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        var conservativeProjects = new List<string>();
        void Enqueue(string path, string reason)
        {
            if (!current.ContainsKey(path) || reasons.ContainsKey(path)) return;
            reasons[path] = reason; queue.Enqueue(path);
        }
        var oldCs = oldFiles.Values.Where(file => file.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var deleted = full ? [] : oldCs.Keys.Where(path => !current.ContainsKey(path)).ToList();
        var contentChanged = new HashSet<string>(deleted, StringComparer.OrdinalIgnoreCase);
        if (full)
            foreach (var path in current.Keys.Order(StringComparer.OrdinalIgnoreCase)) Enqueue(path, "FullBuild:" + fullReason);
        else
        {
            foreach (var file in current.Values)
            {
                if (!oldCs.TryGetValue(file.Path, out var old)) { Enqueue(file.Path, "Added"); contentChanged.Add(file.Path); }
                else if (old.Hash != file.Hash) { Enqueue(file.Path, "ContentChanged"); contentChanged.Add(file.Path); }
                else if (old.Status != FileStatus.Analyzed) Enqueue(file.Path, "RetryAfter" + old.Status);
            }
            var changedProjects = projectInfo.Keys.Where(project => !oldProjects.TryGetValue(project, out var fingerprint) ||
                fingerprint != projectInfo[project].Fingerprint).ToList();
            foreach (var removed in oldProjects.Keys.Where(project => !projectInfo.ContainsKey(project)))
                diagnostics.Add($"Project removed from solution: {removed}");
            foreach (var project in changedProjects)
                foreach (var affected in WithDependents(project, projectInfo))
                {
                    if (!conservativeProjects.Contains(affected)) conservativeProjects.Add(affected);
                    foreach (var file in current.Values.Where(file => file.Project.Equals(affected, StringComparison.OrdinalIgnoreCase)))
                        Enqueue(file.Path, "ProjectSettingsChanged:" + Path.GetFileNameWithoutExtension(project));
                }
        }

        var extractor = new SemanticExtractor(solution, options.ProcedureWrappers, options.SqlFolder is null ? null : sql.ObjectKeys);
        var analyses = new Dictionary<string, FileAnalysis>(StringComparer.OrdinalIgnoreCase);
        var changedKeys = new HashSet<string>(sql.ChangedKeys, StringComparer.Ordinal);
        var changedNames = new HashSet<string>(StringComparer.Ordinal);
        if (!full)
        {
            foreach (var path in deleted)
                foreach (var (key, name, _) in OldDeclarations(connection, path)) { changedKeys.Add(key); changedNames.Add(name); }
            EnqueueDependents(connection, changedKeys, changedNames, contentChanged, Enqueue);
        }
        while (queue.TryDequeue(out var path))
        {
            token.ThrowIfCancellationRequested();
            var file = current[path];
            FileAnalysis analysis;
            try
            {
                analysis = await extractor.AnalyzeAsync(solution.GetDocument(file.Id)!, file.Hash, file.Text, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                analysis = new FileAnalysis { Path = path, Hash = file.Hash, Project = file.Project, Text = file.Text, Status = FileStatus.Failed };
                analysis.Diagnostics.Add("Analysis failed: " + ex.Message);
                // The impact of a file we could not analyze is unknown: reanalyze its project and dependents.
                foreach (var affected in WithDependents(file.Project, projectInfo))
                {
                    if (!conservativeProjects.Contains(affected)) conservativeProjects.Add(affected);
                    foreach (var other in current.Values.Where(other => other.Project.Equals(affected, StringComparison.OrdinalIgnoreCase)))
                        Enqueue(other.Path, "ConservativeAfterAnalysisFailure:" + Path.GetFileName(path));
                }
            }
            options.FileAnalyzed?.Invoke(path);
            analyses[path] = analysis;
            if (full) continue;
            var keys = new HashSet<string>(StringComparer.Ordinal); var names = new HashSet<string>(StringComparer.Ordinal);
            var newShapes = analysis.Declarations.GroupBy(d => d.Symbol.Key).ToDictionary(g => g.Key, g => g.First().Symbol);
            var oldShapes = OldDeclarations(connection, path).ToDictionary(item => item.Key, item => item, StringComparer.Ordinal);
            foreach (var (key, symbol) in newShapes)
                if (!oldShapes.TryGetValue(key, out var old) || old.Shape != symbol.Shape) { keys.Add(key); names.Add(symbol.Name); }
            foreach (var (key, old) in oldShapes)
                if (!newShapes.ContainsKey(key)) { keys.Add(key); names.Add(old.Name); }
            EnqueueDependents(connection, keys, names, [], Enqueue);
        }
        timings["analysisMs"] = watch.Elapsed.TotalMilliseconds;

        if (!full && analyses.Count == 0 && deleted.Count == 0 && sql.Changed.Count == 0 && sql.Deleted.Count == 0 &&
            projectInfo.Count == oldProjects.Count)
        {
            timings["totalMs"] = total.Elapsed.TotalMilliseconds;
            return new("NoChanges", RelationStore.PublishedGeneration(connection, null), "None", [], [], [], timings, diagnostics, recovered);
        }

        // 5. Publish atomically.
        watch.Restart();
        var reanalyzed = reasons.Select(pair => new ReanalysisReason(pair.Key, pair.Value)).OrderBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToList();
        string kind = full ? "Full" : "Incremental";
        long generation;
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            RelationStore.Execute(connection, transaction,
                "INSERT INTO generation(kind, state, started_utc, extractor_version, toolchain) VALUES($k, 'Building', $s, $v, $t)",
                ("$k", kind), ("$s", DateTimeOffset.UtcNow.ToString("O")), ("$v", ExtractorVersion), ("$t", Toolchain));
            generation = (long)RelationStore.Scalar(connection, transaction, "SELECT last_insert_rowid()")!;
            using (var writer = new StoreWriter(connection, transaction))
            {
                if (full) ClearAll(writer);
                foreach (var path in deleted) DeleteFile(writer, path);
                foreach (var analysis in analyses.Values) { token.ThrowIfCancellationRequested(); WriteAnalysis(writer, analysis, generation); }
                WriteSql(writer, sql, generation);
                WriteProjects(writer, projectInfo, generation);
            }
            if (!full)
                RelationStore.Execute(connection, transaction, """
                    DELETE FROM node WHERE id NOT IN (SELECT from_id FROM relation) AND id NOT IN (SELECT to_id FROM relation WHERE to_id IS NOT NULL)
                      AND id NOT IN (SELECT key_id FROM dep_symbol);
                    DELETE FROM path WHERE id NOT IN (SELECT owner_id FROM relation) AND id NOT IN (SELECT file_id FROM dep_symbol)
                      AND id NOT IN (SELECT file_id FROM dep_name);
                    """);
            RelationStore.Execute(connection, transaction, """
                DELETE FROM symbol WHERE key NOT IN (SELECT symbol_key FROM declaration)
                  AND key NOT IN (SELECT n.key FROM node n WHERE n.id IN (SELECT from_id FROM relation) OR n.id IN (SELECT to_id FROM relation WHERE to_id IS NOT NULL))
                  AND key NOT IN (SELECT symbol_key FROM relation_candidate);
                DELETE FROM content WHERE hash NOT IN (SELECT content_hash FROM file);
                """);
            bool degraded = diagnostics.Any(d => d.StartsWith("Workspace Failure", StringComparison.Ordinal)) ||
                analyses.Values.Any(a => a.Status != FileStatus.Analyzed);
            timings["writeMs"] = watch.Elapsed.TotalMilliseconds;
            timings["totalMs"] = total.Elapsed.TotalMilliseconds;
            var scope = new { reanalyzed, deleted, conservativeProjects, sqlChanged = sql.Changed.Select(s => s.Path), sqlDeleted = sql.Deleted };
            RelationStore.Execute(connection, transaction,
                "UPDATE generation SET state=$st, completed_utc=$c, scope_json=$scope, stats_json=$stats WHERE id=$id",
                ("$st", degraded ? "PublishedWithDiagnostics" : "Published"), ("$c", DateTimeOffset.UtcNow.ToString("O")),
                ("$scope", RelationStore.ToJson(scope)), ("$stats", RelationStore.ToJson(new { timings, diagnostics })), ("$id", generation));
            RelationStore.SetMeta(connection, transaction, "published_generation", generation.ToString());
            RelationStore.SetMeta(connection, transaction, "solution_path", solutionPath);
            RelationStore.SetMeta(connection, transaction, "extractor_version", ExtractorVersion);
            RelationStore.SetMeta(connection, transaction, "analysis_settings", analysisSettings);
            options.BeforeCommit?.Invoke();
            token.ThrowIfCancellationRequested();
            transaction.Commit();
        }
        return new("Published", generation, kind, reanalyzed, deleted, conservativeProjects, timings, diagnostics, recovered);
    }

    // Store preparation ------------------------------------------------------------------------------------------

    /// <summary>Fingerprint of index options that change extraction output: Db wrapper rules and whether/where SQL is indexed.</summary>
    private static string AnalysisSettingsFingerprint(RelationIndexOptions options)
    {
        var text = new StringBuilder("wrappers");
        foreach (var rule in options.ProcedureWrappers.Select(rule => $"{rule.TypeFullName}|{rule.MethodName}|{rule.ArgumentIndex}|{rule.ParameterName}")
                     .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            text.Append(';').Append(rule);
        text.Append("|sql:").Append(options.SqlFolder is null ? "-" : Path.GetFullPath(options.SqlFolder).TrimEnd(Path.DirectorySeparatorChar).ToLowerInvariant());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>Returns the reason a full build is required (null for incremental) and the recovered-from note.</summary>
    private static (string? FullReason, string? Recovered) PrepareStore(string databasePath, string solutionPath, string analysisSettings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        string? recovered = null;
        if (File.Exists(databasePath))
        {
            try
            {
                using var connection = RelationStore.Connect(databasePath, readOnly: false);
                RelationStore.Validate(connection);
                if (RelationStore.GetMeta(connection, null, "extractor_version") != ExtractorVersion) return ("ExtractorVersionChanged", null);
                if (!string.Equals(RelationStore.GetMeta(connection, null, "solution_path"), solutionPath, StringComparison.OrdinalIgnoreCase))
                    return ("SolutionChanged", null);
                if (RelationStore.PublishedGeneration(connection, null) == 0) return ("NeverPublished", null);
                // Rule settings change which relations any file produces; the affected files cannot be narrowed safely.
                if (RelationStore.GetMeta(connection, null, "analysis_settings") != analysisSettings) return ("AnalysisSettingsChanged", null);
                return (null, null);
            }
            catch (Exception ex) when (ex is RelationIndexUnavailableException or SqliteException)
            {
                var aside = databasePath + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
                File.Move(databasePath, aside);
                foreach (var suffix in new[] { "-wal", "-shm" })
                    if (File.Exists(databasePath + suffix)) File.Move(databasePath + suffix, aside + suffix);
                recovered = $"{(ex as RelationIndexUnavailableException)?.Reason ?? ex.Message}; moved to {aside}";
            }
        }
        using (var connection = RelationStore.Connect(databasePath, readOnly: false))
            RelationStore.Create(connection, solutionPath, ExtractorVersion);
        return (recovered is null ? "NewIndex" : recovered.StartsWith("SchemaMismatch", StringComparison.Ordinal) ? "SchemaChanged" : "RecoveredFromCorruption",
            recovered);
    }

    /// <summary>Audit row for a refresh that did not publish. The published generation is untouched.</summary>
    private static void RecordFailure(string databasePath, Exception ex)
    {
        if (!File.Exists(databasePath)) return;
        try
        {
            using var connection = RelationStore.Connect(databasePath, readOnly: false);
            RelationStore.Validate(connection);
            RelationStore.Execute(connection, null,
                "INSERT INTO generation(kind, state, started_utc, completed_utc, extractor_version, toolchain, error) VALUES($k, $s, $t, $t, $v, $tc, $e)",
                ("$k", "Refresh"), ("$s", ex is OperationCanceledException ? "Cancelled" : "Failed"), ("$t", DateTimeOffset.UtcNow.ToString("O")),
                ("$v", ExtractorVersion), ("$tc", Toolchain), ("$e", ex.GetType().Name + ": " + ex.Message));
        }
        catch (Exception recordError) when (recordError is SqliteException or RelationIndexUnavailableException or IOException) { }
    }

    // Project inputs ---------------------------------------------------------------------------------------------

    internal sealed record ProjectInput(string Name, string Assembly, string Fingerprint, string[] References);

    private static async Task<Dictionary<string, ProjectInput>> ProjectFingerprintsAsync(Solution solution, CancellationToken token)
    {
        var referenceHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, ProjectInput>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in solution.Projects.Where(project => project.Language == LanguageNames.CSharp && project.FilePath is not null))
        {
            var text = new StringBuilder();
            text.Append(project.AssemblyName).Append('|');
            if (project.ParseOptions is CSharpParseOptions parse)
                text.Append(parse.LanguageVersion).Append('|').Append(parse.DocumentationMode).Append('|')
                    .AppendJoin(',', parse.PreprocessorSymbolNames.Order(StringComparer.Ordinal)).Append('|');
            if (project.CompilationOptions is CSharpCompilationOptions compilation)
                text.Append(compilation.OutputKind).Append(compilation.NullableContextOptions).Append(compilation.AllowUnsafe)
                    .Append(compilation.Platform).Append(compilation.CheckOverflow).Append('|')
                    .AppendJoin(',', compilation.Usings).Append('|');
            foreach (var reference in project.MetadataReferences.OfType<PortableExecutableReference>()
                         .Select(reference => reference.FilePath).OfType<string>().Order(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                if (!referenceHashes.TryGetValue(reference, out var hash))
                {
                    if (File.Exists(reference))
                    {
                        await using var stream = File.OpenRead(reference);
                        hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
                    }
                    else hash = "missing";
                    referenceHashes[reference] = hash;
                }
                text.Append("ref:").Append(reference).Append('=').Append(hash).Append('|');
            }
            var references = project.ProjectReferences.Select(reference => solution.GetProject(reference.ProjectId)?.FilePath)
                .OfType<string>().Select(Path.GetFullPath).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            // Document additions/removals are handled per file (with dependency invalidation), not as a project setting.
            foreach (var reference in references) text.Append("project:").Append(reference).Append('|');
            foreach (var config in project.AnalyzerConfigDocuments.Select(document => document.FilePath).OfType<string>().Order(StringComparer.OrdinalIgnoreCase))
                text.Append("config:").Append(config).Append('=')
                    .Append(File.Exists(config) ? Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(config, token))) : "missing").Append('|');
            result[Path.GetFullPath(project.FilePath!)] = new(project.Name, project.AssemblyName,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))), references);
        }
        return result;
    }

    private static IEnumerable<string> WithDependents(string project, Dictionary<string, ProjectInput> projects)
    {
        var result = new List<string> { project };
        for (int index = 0; index < result.Count; index++)
            foreach (var (path, info) in projects)
                if (info.References.Contains(result[index], StringComparer.OrdinalIgnoreCase) &&
                    !result.Contains(path, StringComparer.OrdinalIgnoreCase)) result.Add(path);
        return result;
    }

    // Dependency lookup ------------------------------------------------------------------------------------------

    private static void EnqueueDependents(SqliteConnection connection, IReadOnlyCollection<string> keys, IReadOnlyCollection<string> names,
        IReadOnlyCollection<string> files, Action<string, string> enqueue)
    {
        foreach (var key in keys)
            foreach (var file in RelationStore.Query(connection, null, "SELECT file FROM dep_symbol_v WHERE key=$k ORDER BY file", r => r.GetString(0), ("$k", key)))
                enqueue(file, "SymbolChanged:" + key);
        foreach (var name in names)
            foreach (var file in RelationStore.Query(connection, null, "SELECT file FROM dep_name_v WHERE name=$n ORDER BY file", r => r.GetString(0), ("$n", name)))
                enqueue(file, "NameChanged:" + name);
        foreach (var changed in files)
            foreach (var (file, rule) in RelationStore.Query(connection, null, "SELECT file, rule FROM dep_file WHERE depends_on=$f ORDER BY file",
                         r => (r.GetString(0), r.GetString(1)), ("$f", changed)))
                enqueue(file, $"RuleDependencyChanged:{rule}:{Path.GetFileName(changed)}");
    }

    private static List<(string Key, string Name, string? Shape)> OldDeclarations(SqliteConnection connection, string path) =>
        RelationStore.Query(connection, null,
            "SELECT DISTINCT s.key, s.name, s.shape FROM declaration d JOIN symbol s ON s.key=d.symbol_key WHERE d.file=$f",
            r => (r.GetString(0), r.GetString(1), r.NullableString(2)), ("$f", path));

    private static Dictionary<string, OldFile> ReadFiles(SqliteConnection connection) =>
        RelationStore.Query(connection, null, "SELECT path, content_hash, project, status FROM file",
            r => new OldFile(r.GetString(0), r.GetString(1), r.NullableString(2), r.GetString(3)))
            .ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, string> ReadProjects(SqliteConnection connection) =>
        RelationStore.Query(connection, null, "SELECT path, fingerprint FROM project", r => (r.GetString(0), r.GetString(1)))
            .ToDictionary(item => item.Item1, item => item.Item2, StringComparer.OrdinalIgnoreCase);

    // SQL --------------------------------------------------------------------------------------------------------

    private sealed record SqlState(List<SqlFileSnapshot> Changed, List<string> Deleted, HashSet<string> ObjectKeys, HashSet<string> ChangedKeys);

    private static async Task<SqlState> ReadSqlAsync(string? folder, Dictionary<string, OldFile> oldFiles, SqliteConnection connection,
        bool full, CancellationToken token)
    {
        var state = new SqlState([], [], new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        var oldSql = oldFiles.Values.Where(file => file.Path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (folder is not null)
        {
            foreach (var path in Directory.EnumerateFiles(Path.GetFullPath(folder), "*.sql", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                seen.Add(path);
                var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path, token)));
                var oldKeys = full ? [] : OldDeclarations(connection, path).Select(item => item.Key).ToList();
                if (!full && oldSql.TryGetValue(path, out var old) && old.Hash == hash)
                {
                    state.ObjectKeys.UnionWith(oldKeys);
                    continue;
                }
                var snapshot = await SqlCatalog.ReadAsync(path, token);
                state.Changed.Add(snapshot);
                var newKeys = snapshot.Objects.Select(item => item.Key).ToList();
                state.ObjectKeys.UnionWith(newKeys);
                state.ChangedKeys.UnionWith(newKeys.Except(oldKeys).Concat(oldKeys.Except(newKeys)));
            }
        }
        foreach (var path in oldSql.Keys.Where(path => !seen.Contains(path)))
        {
            state.Deleted.Add(path);
            state.ChangedKeys.UnionWith(OldDeclarations(connection, path).Select(item => item.Key));
        }
        return state;
    }

    // Writes -----------------------------------------------------------------------------------------------------

    private static void ClearAll(StoreWriter writer)
    {
        writer.Execute("""
            DELETE FROM relation_candidate; DELETE FROM relation; DELETE FROM declaration; DELETE FROM dep_symbol;
            DELETE FROM dep_name; DELETE FROM dep_file; DELETE FROM symbol; DELETE FROM file; DELETE FROM project; DELETE FROM content;
            DELETE FROM node; DELETE FROM path;
            """);
        writer.ForgetIds();
    }

    private static void DeleteOwned(StoreWriter writer, string path) =>
        writer.Execute("""
            DELETE FROM relation_candidate WHERE relation_id IN (SELECT id FROM relation WHERE owner_id=$o);
            DELETE FROM relation WHERE owner_id=$o; DELETE FROM declaration WHERE file=$f;
            DELETE FROM dep_symbol WHERE file_id=$o; DELETE FROM dep_name WHERE file_id=$o; DELETE FROM dep_file WHERE file=$f;
            """, ("$o", writer.ExistingPathId(path)), ("$f", path));

    private static void DeleteFile(StoreWriter writer, string path)
    {
        DeleteOwned(writer, path);
        writer.Execute("DELETE FROM file WHERE path=$f", ("$f", path));
    }

    private static void WriteContent(StoreWriter writer, string hash, string kind, string text) =>
        writer.Execute("INSERT OR IGNORE INTO content(hash, kind, data) VALUES($h, $k, $d)",
            ("$h", hash), ("$k", kind), ("$d", RelationStore.Compress(text)));

    private static void WriteFileRow(StoreWriter writer, string path, string kind, string? project,
        string hash, string status, IReadOnlyList<string> diagnostics, long generation) =>
        writer.Execute("""
            INSERT INTO file(path, kind, project, content_hash, status, diagnostics_json, generation) VALUES($p, $k, $pr, $h, $s, $d, $g)
            ON CONFLICT(path) DO UPDATE SET kind=excluded.kind, project=excluded.project, content_hash=excluded.content_hash,
              status=excluded.status, diagnostics_json=excluded.diagnostics_json, generation=excluded.generation
            """, ("$p", path), ("$k", kind), ("$pr", project), ("$h", hash), ("$s", status), ("$d", RelationStore.ToJson(diagnostics)), ("$g", generation));

    private static void WriteAnalysis(StoreWriter writer, FileAnalysis analysis, long generation)
    {
        DeleteOwned(writer, analysis.Path);
        WriteContent(writer, analysis.Hash, "CSharp", analysis.Text);
        WriteFileRow(writer, analysis.Path, "CSharp", analysis.Project, analysis.Hash, analysis.Status, analysis.Diagnostics, generation);
        var declared = analysis.Declarations.Select(d => d.Symbol.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var symbol in analysis.Symbols.Values)
            writer.Execute(declared.Contains(symbol.Key)
                ? """
                  INSERT INTO symbol(key, kind, name, display, container, project, is_source, shape, generation) VALUES($k, $kind, $n, $d, $c, $p, $s, $sh, $g)
                  ON CONFLICT(key) DO UPDATE SET kind=excluded.kind, name=excluded.name, display=excluded.display, container=excluded.container,
                    project=excluded.project, is_source=excluded.is_source, shape=excluded.shape, generation=excluded.generation
                  """
                : "INSERT OR IGNORE INTO symbol(key, kind, name, display, container, project, is_source, shape, generation) VALUES($k, $kind, $n, $d, $c, $p, $s, $sh, $g)",
                ("$k", symbol.Key), ("$kind", symbol.Kind), ("$n", symbol.Name), ("$d", symbol.Display), ("$c", symbol.Container),
                ("$p", symbol.Project), ("$s", symbol.IsSource ? 1 : 0), ("$sh", symbol.Shape), ("$g", generation));
        foreach (var declaration in analysis.Declarations)
            writer.Execute(
                "INSERT OR IGNORE INTO declaration(symbol_key, file, start_line, end_line, body_start, body_end) VALUES($k, $f, $s, $e, $bs, $be)",
                ("$k", declaration.Symbol.Key), ("$f", analysis.Path), ("$s", declaration.StartLine), ("$e", declaration.EndLine),
                ("$bs", declaration.BodyStartLine), ("$be", declaration.BodyEndLine));
        long owner = writer.PathId(analysis.Path);
        foreach (var relation in analysis.Relations)
        {
            writer.Execute("""
                INSERT INTO relation(owner_id, from_id, to_id, kind, execution, binding, provenance, target_name, unresolved_reason,
                  start_line, start_col, end_line, end_col, stmt_start, stmt_end, conditions_json, detail, rule_file, rule_line, generation)
                VALUES($o, $f, $t, $k, $x, $b, $p, $n, $r, $sl, $sc, $el, $ec, $ss, $se, $c, $d, $rf, $rl, $g)
                """, ("$o", owner), ("$f", writer.NodeId(relation.FromKey)), ("$t", relation.ToKey is null ? null : writer.NodeId(relation.ToKey)),
                ("$k", relation.Kind), ("$x", relation.Execution),
                ("$b", relation.Binding), ("$p", relation.Provenance), ("$n", relation.TargetName), ("$r", relation.UnresolvedReason),
                ("$sl", relation.Evidence.StartLine), ("$sc", relation.Evidence.StartColumn), ("$el", relation.Evidence.EndLine),
                ("$ec", relation.Evidence.EndColumn), ("$ss", relation.StatementStartLine), ("$se", relation.StatementEndLine),
                ("$c", relation.Conditions.Count == 0 ? null : RelationStore.ToJson(relation.Conditions)), ("$d", relation.Detail),
                ("$rf", relation.RuleFile), ("$rl", relation.RuleLine), ("$g", generation));
            if (relation.Candidates.Count == 0) continue;
            var id = (long)writer.Scalar("SELECT last_insert_rowid()")!;
            foreach (var candidate in relation.Candidates)
                writer.Execute("INSERT INTO relation_candidate(relation_id, symbol_key, source) VALUES($r, $k, $s)",
                    ("$r", id), ("$k", candidate.SymbolKey), ("$s", candidate.Source));
        }
        // Metadata symbols never change shape inside one generation (a changed reference DLL is a project-setting change),
        // so dependencies on them can never trigger reanalysis and are not stored.
        foreach (var key in analysis.SymbolDependencies)
            if (!analysis.Symbols.TryGetValue(key, out var symbol) || symbol.IsSource)
                writer.Execute("INSERT OR IGNORE INTO dep_symbol(file_id, key_id) VALUES($f, $k)", ("$f", owner), ("$k", writer.NodeId(key)));
        foreach (var name in analysis.NameDependencies)
            writer.Execute("INSERT OR IGNORE INTO dep_name(file_id, name) VALUES($f, $n)", ("$f", owner), ("$n", name));
        foreach (var (file, rule) in analysis.FileDependencies)
            writer.Execute("INSERT OR IGNORE INTO dep_file(file, depends_on, rule) VALUES($f, $d, $r)",
                ("$f", analysis.Path), ("$d", Path.GetFullPath(file)), ("$r", rule));
    }

    private static void WriteSql(StoreWriter writer, SqlState sql, long generation)
    {
        foreach (var path in sql.Deleted) DeleteFile(writer, path);
        foreach (var file in sql.Changed)
        {
            DeleteOwned(writer, file.Path);
            WriteContent(writer, file.Hash, "Sql", file.Text);
            WriteFileRow(writer, file.Path, "Sql", null, file.Hash,
                file.Diagnostics.Count == 0 ? FileStatus.Analyzed : FileStatus.Failed, file.Diagnostics, generation);
            foreach (var item in file.Objects)
            {
                writer.Execute("""
                    INSERT INTO symbol(key, kind, name, display, container, project, is_source, shape, generation) VALUES($k, $kind, $n, $n, NULL, NULL, 1, $sh, $g)
                    ON CONFLICT(key) DO UPDATE SET kind=excluded.kind, name=excluded.name, display=excluded.display, is_source=1, shape=excluded.shape, generation=excluded.generation
                    """, ("$k", item.Key), ("$kind", item.Kind), ("$n", item.Name), ("$sh", item.Kind + "|" + item.Key), ("$g", generation));
                writer.Execute(
                    "INSERT OR IGNORE INTO declaration(symbol_key, file, start_line, end_line, body_start, body_end) VALUES($k, $f, $s, $e, $s, $e)",
                    ("$k", item.Key), ("$f", file.Path), ("$s", item.StartLine), ("$e", item.EndLine));
            }
        }
    }

    private static void WriteProjects(StoreWriter writer, Dictionary<string, ProjectInput> projects, long generation)
    {
        writer.Execute("DELETE FROM project");
        foreach (var (path, info) in projects)
            writer.Execute(
                "INSERT INTO project(path, name, assembly, fingerprint, references_json, generation) VALUES($p, $n, $a, $f, $r, $g)",
                ("$p", path), ("$n", info.Name), ("$a", info.Assembly), ("$f", info.Fingerprint), ("$r", RelationStore.ToJson(info.References)), ("$g", generation));
    }
}
