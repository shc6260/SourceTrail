using System.ComponentModel;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using SourceTrail.Core.Models;
using SourceTrail.Relations;

namespace SourceTrail.Mcp.Tools;

/// <summary>Relations section: where the semantic relation index lives and which DB wrapper calls name procedures.</summary>
public sealed class RelationOptions
{
    /// <summary>SQLite file of the relation index. Empty: LocalAppData\SourceTrail\relations\&lt;solution path&gt;.db.</summary>
    public string DatabasePath { get; set; } = "";

    public WrapperRuleOptions[] ProcedureWrappers { get; set; } = [];

    public string ResolveDatabasePath(string solutionPath)
    {
        if (!string.IsNullOrWhiteSpace(DatabasePath)) return Path.GetFullPath(DatabasePath);
        var name = new System.Text.StringBuilder();
        foreach (var c in Path.GetFullPath(solutionPath)) name.Append(char.IsLetterOrDigit(c) || c is '.' or '_' ? c : '-');
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SourceTrail", "relations",
            name.ToString().Trim('-') + ".db");
    }

    public IReadOnlyList<ProcedureWrapperRule> Rules() =>
        ProcedureWrappers.Where(rule => !string.IsNullOrWhiteSpace(rule.TypeFullName) && !string.IsNullOrWhiteSpace(rule.MethodName))
            .Select(rule => new ProcedureWrapperRule(rule.TypeFullName, rule.MethodName, rule.ArgumentIndex,
                string.IsNullOrWhiteSpace(rule.ParameterName) ? null : rule.ParameterName)).ToArray();
}

public sealed class WrapperRuleOptions
{
    public string TypeFullName { get; set; } = "";
    public string MethodName { get; set; } = "";
    public int ArgumentIndex { get; set; }
    public string? ParameterName { get; set; }
}

public sealed record RelationIndexSummary(string Outcome, string Kind, long PublishedGeneration, string DatabasePath, string SolutionPath,
    string? SqlFolder, int WrapperRules, int ReanalyzedCount, IReadOnlyDictionary<string, int> ReanalyzedReasons,
    IReadOnlyList<ReanalysisReason> ReanalyzedSample, IReadOnlyList<string> DeletedFiles, IReadOnlyList<string> ConservativeProjects,
    IReadOnlyDictionary<string, double> TimingsMs, int DiagnosticCount, IReadOnlyList<string> Diagnostics, string? RecoveredFrom);

public sealed record RelationPathAnswer(PathView Path, ExcerptSet? Source);

[McpServerToolType]
public sealed class RelationTools(AnalysisOptions analysis, DatabaseOptions database, RelationOptions relations, RelationGate gate,
    ILogger<RelationTools> logger)
{
    private const string Unavailable = "Relation index is not available. Run prepare_relation_index first (a full build of a large solution can take several minutes).";

    [McpServerTool(Name = "prepare_relation_index", ReadOnly = false, Destructive = false),
     Description("Builds or refreshes the semantic relation index (Roslyn binding of the configured .sln with MSBuild project evaluation, SQL folder definitions, DB wrapper / TableAdapter / WCF contract rules). Incremental by content hash: unchanged files are reused, a no-change refresh takes seconds, a first build of a large solution several minutes. Publishes one generation atomically; source files are only read. Returns counts and timings. trace_path, get_relations and read_indexed_source read only the published index.")]
    public async Task<RelationIndexSummary> PrepareRelationIndex(CancellationToken cancellationToken)
    {
        var solution = analysis.SolutionPath;
        if (string.IsNullOrWhiteSpace(solution) || !File.Exists(solution) ||
            !(solution.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || solution.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)))
            throw new ModelContextProtocol.McpException($"Analysis.SolutionPath must be an existing .sln file for the relation index, not '{solution}'.");
        var path = relations.ResolveDatabasePath(solution);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sql = string.IsNullOrWhiteSpace(database.SqlFolder) ? null : database.SqlFolder;
        var rules = relations.Rules();
        await gate.Semaphore.WaitAsync(cancellationToken);
        try
        {
            var result = await RelationIndexer.RefreshAsync(new RelationIndexOptions
            {
                SolutionPath = solution, DatabasePath = path, SqlFolder = sql, ProcedureWrappers = rules
            }, cancellationToken);
            logger.LogInformation("Relation index {Outcome} ({Kind}) generation {Generation}.", result.Outcome, result.Kind, result.PublishedGeneration);
            return new(result.Outcome, result.Kind, result.PublishedGeneration, path, solution, sql, rules.Count, result.Reanalyzed.Count,
                result.Reanalyzed.GroupBy(r => r.Reason).ToDictionary(g => g.Key, g => g.Count()),
                result.Reanalyzed.Take(20).ToArray(), result.DeletedFiles.Take(50).ToArray(), result.ConservativeProjects,
                result.TimingsMs, result.Diagnostics.Count, result.Diagnostics.Take(20).ToArray(), result.RecoveredFrom);
        }
        finally
        {
            gate.Semaphore.Release();
            // The build holds the whole solution's compilations (GBs for a large solution). This server stays resident, so
            // give the memory back to the OS instead of keeping it as a paged-out heap.
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
    }

    [McpServerTool(Name = "trace_path", ReadOnly = true, Destructive = false),
     Description("Finds a path between two symbols in the relation index and returns each step with the source text that proves it (call site, rule evidence line) plus context bodies, all from the indexed generation. start/target accept an exact key (e.g. 'App|M:Ns.Type.Method(System.Object)'), a display name ('Ns.Type.Method(object, System.EventArgs)'), a name without parameters, or a procedure ('dbo.usp_x' / 'sql:dbo.usp_x'). mode: Calls (default; calls, dispatch, rules), CallsAndRegistrations (+ event subscriptions and method groups), Hierarchy, AllReferences. Rules link screens through WCF (wcf:<SOAP Action> nodes) to server implementations and DB wrapper / TableAdapter procedures. Status StaticPath (only bound calls), CandidatePath (dispatch, rule or registration steps), NoPathInAnalyzedScope, NotFound (+ boundaries), or StartNotFound/TargetAmbiguous with candidates. Static relations, not runtime proof. budgetChars limits source text (required evidence first; the rest is listed in Pending for read_indexed_source).")]
    public RelationPathAnswer TracePath(string start, string target, string mode = "Calls", int budgetChars = 20000,
        bool includeContext = true, int maxDepth = 16)
    {
        var parsed = Mode(mode);
        try
        {
            using var snapshot = RelationSnapshot.Open(ExistingDatabase());
            var path = PathFinder.Find(snapshot, new PathRequest(start, target, parsed, MaxDepth: Math.Clamp(maxDepth, 1, 64)));
            var source = path.Steps.Count > 0 ? SourceExcerpts.Build(snapshot, path, Math.Clamp(budgetChars, 1000, 200_000), includeContext) : null;
            return new(RelationViews.Path(path), source);
        }
        catch (RelationIndexUnavailableException error) { throw new ModelContextProtocol.McpException(Unavailable + " (" + error.Reason + ")"); }
    }

    [McpServerTool(Name = "get_relations", ReadOnly = true, Destructive = false),
     Description("One-hop relations of a symbol from the relation index: direction Forward (what it calls/reaches) or Backward (who reaches it), filtered by mode (Calls, CallsAndRegistrations, Hierarchy, AllReferences). The queried symbol is stated once; each step names only the far end (symbol: Forward target / Backward caller) with kind (Invokes, AccessorCall, RuleProcedureCall, RuleAdapterCommand, RuleServiceCall, RuleServiceOperation...), binding, provenance, conditions (enclosing if/loop/row state) and the evidence position (line/column; file only when it differs from the answer's file). No source text: use trace_path or read_indexed_source for that. Calls into framework/library members without source (ToString, LINQ, DataTable...) are omitted and counted in externalOmitted unless includeExternal=true; direct ADO.NET command execution is always kept. Unresolved lists forward relations without a target (InlineSql, NonConstantProcedureName, DelegateInvocation...). Backward also returns same-name unresolved callers. Accepts the same symbol forms as trace_path, plus 'wcf:<Action>'. Compact by default: each enclosing condition is listed once in conditions and steps refer to it by index (if: [0, 2], outermost first); execution, binding, provenance and nature appear only when they are not the usual Call / Bound / Semantic-or-rule / Call-or-Rule. full=true returns every field on every step.")]
    public RelationsView GetRelations(string symbol, string direction = "Forward", string mode = "Calls", bool includeExternal = false, bool full = false)
    {
        if (!Enum.TryParse<TraversalDirection>(direction, true, out var parsedDirection))
            throw new ModelContextProtocol.McpException("direction must be Forward or Backward.");
        try
        {
            using var snapshot = RelationSnapshot.Open(ExistingDatabase());
            return RelationViews.Relations(snapshot, RelationQueries.GetRelations(snapshot, symbol, parsedDirection, new TraversalOptions(Mode(mode))),
                includeExternal, full);
        }
        catch (RelationIndexUnavailableException error) { throw new ModelContextProtocol.McpException(Unavailable + " (" + error.Reason + ")"); }
    }

    [McpServerTool(Name = "read_indexed_source", ReadOnly = true, Destructive = false),
     Description("Reads source text of a file as stored in the relation index generation (not the disk file), for lines startLine..endLine up to maxChars. Pass contentHash from a trace_path excerpt to get IndexedVersionChanged instead of text from another version. DiskMatches=false means the disk file changed after indexing. Use it to continue Pending or incomplete excerpts (NextStartLine/NextColumn).")]
    public SourceRead ReadIndexedSource(string file, int startLine, int endLine, string? contentHash = null, int maxChars = 20000, int startColumn = 1)
    {
        try
        {
            using var snapshot = RelationSnapshot.Open(ExistingDatabase());
            return SourceExcerpts.Read(snapshot, file, contentHash, startLine, endLine, Math.Clamp(maxChars, 100, 200_000), startColumn);
        }
        catch (RelationIndexUnavailableException error) { throw new ModelContextProtocol.McpException(Unavailable + " (" + error.Reason + ")"); }
    }

    private string ExistingDatabase()
    {
        if (string.IsNullOrWhiteSpace(analysis.SolutionPath)) throw new ModelContextProtocol.McpException("Analysis.SolutionPath is not configured.");
        var path = relations.ResolveDatabasePath(analysis.SolutionPath);
        if (!File.Exists(path)) throw new ModelContextProtocol.McpException(Unavailable);
        return path;
    }

    private static TraversalMode Mode(string mode) => Enum.TryParse<TraversalMode>(mode, true, out var parsed)
        ? parsed : throw new ModelContextProtocol.McpException("mode must be Calls, CallsAndRegistrations, Hierarchy or AllReferences.");
}

/// <summary>One relation index refresh at a time per server (reads use their own snapshot and do not wait).</summary>
public sealed class RelationGate
{
    public SemaphoreSlim Semaphore { get; } = new(1, 1);
}
