using System.Diagnostics;
using System.Text;
using SourceTrail.Relations;
using Xunit;

namespace SourceTrail.Tests;

[CollectionDefinition("Relations", DisableParallelization = true)]
public sealed class RelationCollection { }

/// <summary>A private, restored copy of tests/Fixtures/Relations. Tests may edit it freely.</summary>
internal sealed class RelationTestWorkspace : IDisposable
{
    public static readonly ProcedureWrapperRule[] Wrappers =
        [new("Rel.Core.Db", "ExecuteProcedure", 0), new("Rel.Core.Db", "ExecuteDefault", 0)];

    public string Root { get; }
    public string Solution => Path.Combine(Root, "Relations.sln");
    public string Database => Path.Combine(Root, "index.db");
    public string Sql => Path.Combine(Root, "Sql");

    private RelationTestWorkspace(string root) => Root = root;

    public static RelationTestWorkspace Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "sourcetrail-relations-" + Guid.NewGuid().ToString("N"));
        Copy(Path.Combine(RepositoryRoot(), "tests", "Fixtures", "Relations"), root);
        var workspace = new RelationTestWorkspace(root);
        var restore = Run("dotnet", $"restore \"{workspace.Solution}\" --nologo -v q --disable-build-servers", root, TimeSpan.FromMinutes(3));
        Assert.True(restore.ExitCode == 0, "dotnet restore failed: " + restore.Output);
        return workspace;
    }

    public string PathOf(string relative) => Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));

    public Task<RefreshResult> RefreshAsync(string? database = null, Action<string>? fileAnalyzed = null, Action? beforeCommit = null,
        CancellationToken token = default) =>
        RelationIndexer.RefreshAsync(new RelationIndexOptions
        {
            SolutionPath = Solution, DatabasePath = database ?? Database, SqlFolder = Sql, ProcedureWrappers = Wrappers,
            FileAnalyzed = fileAnalyzed, BeforeCommit = beforeCommit
        }, token);

    public RelationSnapshot Open(string? database = null) => RelationSnapshot.Open(database ?? Database);

    public void Replace(string relative, string oldText, string newText)
    {
        var path = PathOf(relative);
        var text = File.ReadAllText(path);
        Assert.Contains(oldText, text);
        File.WriteAllText(path, text.Replace(oldText, newText), new UTF8Encoding(false));
    }

    public void Write(string relative, string text) => File.WriteAllText(PathOf(relative), text, new UTF8Encoding(false));

    /// <summary>Asserts the incremental index equals a full rebuild of the same files (relations, declarations, dependencies...).</summary>
    public async Task AssertEquivalentToFullRebuildAsync(IReadOnlyList<ProcedureWrapperRule>? wrappers = null)
    {
        var fresh = Path.Combine(Root, "fresh-" + Guid.NewGuid().ToString("N") + ".db");
        var result = wrappers is null ? await RefreshAsync(fresh) : await RelationIndexer.RefreshAsync(new RelationIndexOptions
        {
            SolutionPath = Solution, DatabasePath = fresh, SqlFolder = Sql, ProcedureWrappers = wrappers
        }, CancellationToken.None);
        Assert.Equal("Full", result.Kind);
        var incremental = RelationDump.Lines(Database);
        var full = RelationDump.Lines(fresh);
        var missing = full.Except(incremental).Take(5).ToArray();
        var extra = incremental.Except(full).Take(5).ToArray();
        Assert.True(missing.Length == 0 && extra.Length == 0,
            "Incremental index differs from full rebuild.\nMissing:\n" + string.Join("\n", missing) + "\nExtra:\n" + string.Join("\n", extra));
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "SourceTrail.sln"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    public static (int ExitCode, string Output) Run(string file, string arguments, string directory, TimeSpan timeout)
    {
        var start = new ProcessStartInfo(file, arguments)
        {
            WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeout)) { process.Kill(entireProcessTree: true); throw new TimeoutException(file + " " + arguments); }
        return (process.ExitCode, output.Result + error.Result);
    }

    private static void Copy(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
            if (!file.EndsWith(".db", StringComparison.OrdinalIgnoreCase)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (var directory in Directory.GetDirectories(source))
        {
            var name = Path.GetFileName(directory);
            if (name is "bin" or "obj") continue;
            Copy(directory, Path.Combine(destination, name));
        }
    }
}

/// <summary>Order-independent text dump of everything an index generation publishes, without ids and generation numbers.</summary>
internal static class RelationDump
{
    public static HashSet<string> Lines(string database)
    {
        using var connection = RelationStore.Connect(database, readOnly: true);
        var lines = new HashSet<string>(StringComparer.Ordinal);
        void Add(string table, string sql)
        {
            foreach (var row in RelationStore.Query(connection, null, sql, r =>
                         string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "∅" : Convert.ToString(r.GetValue(i))))))
                lines.Add(table + ":" + row);
        }
        Add("file", "SELECT path, kind, project, content_hash, status, diagnostics_json FROM file");
        Add("symbol", "SELECT key, kind, name, display, container, project, is_source, shape FROM symbol");
        Add("declaration", "SELECT symbol_key, file, start_line, end_line, body_start, body_end FROM declaration");
        Add("relation", """
            SELECT owner_file, from_key, to_key, kind, execution, binding, provenance, target_name, unresolved_reason, start_line, start_col,
              end_line, end_col, stmt_start, stmt_end, conditions_json, detail, rule_file, rule_line,
              (SELECT group_concat(symbol_key || '/' || source, ';') FROM (SELECT symbol_key, source FROM relation_candidate c WHERE c.relation_id = relation.id ORDER BY symbol_key))
            FROM relation_v relation
            """);
        Add("dep_symbol", "SELECT file, key FROM dep_symbol_v");
        Add("dep_name", "SELECT file, name FROM dep_name_v");
        Add("dep_file", "SELECT file, depends_on, rule FROM dep_file");
        Add("project", "SELECT path, name, assembly, fingerprint, references_json FROM project");
        Add("content", "SELECT hash, kind FROM content");
        return lines;
    }
}
