using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SourceTrail.Relations;

/// <summary>
/// One relation as sent to a client. <see cref="Symbol"/> is the far end only (Forward: target, Backward: caller); the near end is the
/// queried symbol, stated once in the answer. The stored endpoints appear only when they differ from the traversal (candidate, dispatch).
/// </summary>
public sealed record RelationEdge(string? Symbol, string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Execution,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Binding,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Provenance, int Line, int Column)
{
    /// <summary>Compact answers: indexes into the answer's <c>Conditions</c> table (outermost first) instead of the condition texts.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<int>? If { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Nature { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool IsStatic { get; init; }
    /// <summary>Set only when the file differs from the answer's <c>File</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? File { get; init; }
    /// <summary>"start-end" of the enclosing statement when it spans more than the evidence line.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Statement { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? Conditions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TargetName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? UnresolvedReason { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Detail { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? RuleFile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? RuleLine { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<RelationCandidate>? Candidates { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StoredFrom { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StoredTo { get; init; }
}

/// <summary>get_relations answer. Candidates are listed only when the symbol was not found or was ambiguous.</summary>
public sealed record RelationsView(string Status, long Generation, string GenerationState, SymbolRecord? Symbol, string Direction, string Mode,
    string? File, IReadOnlyList<RelationEdge> Steps, int ExternalOmitted, IReadOnlyList<RelationEdge> Unresolved,
    IReadOnlyList<RelationEdge> PossibleUnresolvedCallers)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<SymbolRecord>? Candidates { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Notice { get; init; }
    /// <summary>Compact answers: each distinct enclosing condition once; steps point at it with <see cref="RelationEdge.If"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? Conditions { get; init; }
}

public sealed record PathStepView(int Index, string From, string To, string Nature, bool IsStatic, string Kind, string Binding,
    string Provenance, string File, int Line, int Column)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Statement { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? Conditions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Detail { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? RuleFile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? RuleLine { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StoredFrom { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StoredTo { get; init; }
}

public sealed record BoundaryView(string Node, string Kind, string Detail)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? File { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Line { get; init; }
}

/// <summary>trace_path answer. Start/target candidates are listed only when a name did not resolve to exactly one symbol.</summary>
public sealed record PathView(string Status, long Generation, string GenerationState, SymbolRecord? Start, SymbolRecord? Target,
    IReadOnlyList<PathStepView> Steps, IReadOnlyList<string> StopReasons, IReadOnlyList<BoundaryView> Boundaries,
    IReadOnlyList<string> Frontier, int FrontierCount, int Visited, double ElapsedMs, string Notice)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<SymbolRecord>? StartCandidates { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<SymbolRecord>? TargetCandidates { get; init; }
}

/// <summary>Client-facing projections of relation answers: no repeated keys, framework calls folded into a count.</summary>
public static partial class RelationViews
{
    public const string ExternalNotice = "Calls into framework/library members (no source in the solution) are omitted and counted in ExternalOmitted; direct ADO.NET command execution is kept. Pass includeExternal=true to list them.";

    /// <summary>
    /// <paramref name="full"/> false (the default for clients) gives the compact form: conditions listed once and referenced by index,
    /// and per-step fields left out when they only restate the default (Call execution, Bound binding, Semantic/rule provenance,
    /// Call/Rule nature, the static flag, the WCF detail already named by the wcf: key).
    /// </summary>
    public static RelationsView Relations(RelationSnapshot snapshot, RelationsResult result, bool includeExternal, bool full)
    {
        var view = Relations(snapshot, result, includeExternal);
        if (full) return view;
        var table = new List<string>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        RelationEdge Compact(RelationEdge edge)
        {
            bool rule = edge.Kind.StartsWith("Rule", StringComparison.Ordinal);
            return edge with
            {
                Execution = edge.Execution is "Call" or "RuleCall" ? null : edge.Execution,
                Binding = edge.Binding == "Bound" || (rule && edge.Binding == "NotApplicable") ? null : edge.Binding,
                Provenance = edge.Provenance == "Semantic" || edge.Provenance?.StartsWith("Rule:", StringComparison.Ordinal) == true ? null : edge.Provenance,
                Nature = edge.Nature is "Call" or "Rule" ? null : edge.Nature,
                IsStatic = false,
                Detail = edge.Kind is "RuleServiceCall" or "RuleServiceOperation" ? null : edge.Detail,
                Conditions = null,
                If = edge.Conditions?.Select(condition =>
                {
                    if (!index.TryGetValue(condition, out var at)) { at = table.Count; table.Add(condition); index[condition] = at; }
                    return at;
                }).ToArray()
            };
        }
        var steps = view.Steps.Select(Compact).ToArray();
        var unresolved = view.Unresolved.Select(Compact).ToArray();
        var possible = view.PossibleUnresolvedCallers.Select(Compact).ToArray();
        return view with
        {
            Symbol = view.Symbol is null ? null : view.Symbol with { Shape = null },
            Steps = steps, Unresolved = unresolved, PossibleUnresolvedCallers = possible,
            Conditions = table.Count == 0 ? null : table
        };
    }

    public static RelationsView Relations(RelationSnapshot snapshot, RelationsResult result, bool includeExternal)
    {
        bool forward = result.Direction == TraversalDirection.Forward;
        var near = result.Symbol?.Key;
        var kept = new List<TraversalStep>();
        int omitted = 0;
        foreach (var step in result.Steps)
        {
            var far = forward ? step.ToKey : step.FromKey;
            if (!includeExternal && IsExternal(snapshot, step.Relation, far)) { omitted++; continue; }
            kept.Add(step);
        }
        var file = MostCommon(kept.Select(step => step.Relation.OwnerFile)
            .Concat(result.Unresolved.Select(relation => relation.OwnerFile)));
        var steps = kept.Select(step =>
        {
            var far = forward ? step.ToKey : step.FromKey;
            var edge = Edge(step.Relation, far, file) with { Nature = step.Nature, IsStatic = step.IsStatic };
            bool storedDiffers = step.Relation.FromKey != step.FromKey || step.Relation.ToKey != step.ToKey;
            return storedDiffers ? edge with { StoredFrom = step.Relation.FromKey, StoredTo = step.Relation.ToKey } : edge;
        }).ToArray();
        bool resolved = result.Symbol is not null;
        return new(result.Status, result.Generation, result.GenerationState, result.Symbol, result.Direction.ToString(), result.Mode.ToString(),
            file, steps, omitted,
            result.Unresolved.Select(relation => Edge(relation, null, file)).ToArray(),
            result.PossibleUnresolvedCallers.Select(relation => Edge(relation, relation.FromKey, file)).ToArray())
        {
            Candidates = resolved ? null : result.Candidates,
            Notice = omitted > 0 ? ExternalNotice : null
        };
    }

    public static PathView Path(PathResult path)
    {
        bool resolved = path.Start is not null && path.Target is not null;
        var steps = path.Steps.Select(step =>
        {
            var relation = step.Relation;
            var view = new PathStepView(step.Index, step.FromKey, step.ToKey, step.Nature, step.IsStatic, relation.Kind, relation.Binding,
                relation.Provenance, relation.OwnerFile, relation.Evidence.StartLine, relation.Evidence.StartColumn)
            {
                Statement = Statement(relation), Conditions = relation.Conditions.Count == 0 ? null : relation.Conditions,
                Detail = relation.Detail, RuleFile = relation.RuleFile, RuleLine = relation.RuleLine
            };
            return relation.FromKey != step.FromKey || relation.ToKey != step.ToKey
                ? view with { StoredFrom = relation.FromKey, StoredTo = relation.ToKey } : view;
        }).ToArray();
        var boundaries = path.Boundaries.Select(boundary => new BoundaryView(boundary.Node, boundary.Kind, boundary.Detail)
        {
            File = boundary.Relation?.OwnerFile, Line = boundary.Relation?.Evidence.StartLine
        }).ToArray();
        return new(path.Status, path.Generation, path.GenerationState, path.Start, path.Target, steps, path.StopReasons, boundaries,
            path.Frontier, path.FrontierCount, path.Visited, path.ElapsedMs, path.Notice)
        {
            StartCandidates = resolved ? null : path.StartCandidates,
            TargetCandidates = resolved ? null : path.TargetCandidates
        };
    }

    /// <summary>
    /// A far end with no source in the solution (BCL, DevExpress...). Rule relations (WCF, wrappers, TableAdapters) and direct
    /// ADO.NET command execution are never external here: they are how code reaches services and the database.
    /// </summary>
    public static bool IsExternal(RelationSnapshot snapshot, RelationRecord relation, string? far)
    {
        if (far is null || relation.Kind.StartsWith("Rule", StringComparison.Ordinal)) return false;
        if (snapshot.Symbol(far) is not { IsSource: false }) return false;
        return !AdoExecution().IsMatch(far);
    }

    [GeneratedRegex(@"\|M:System\.Data\.(?:[\w.]+\.)?(?:\w*Command|\w*DataAdapter|IDbCommand|IDataAdapter|IDbDataAdapter)\.(?:Execute\w*|Fill|Update)\b")]
    private static partial Regex AdoExecution();

    private static RelationEdge Edge(RelationRecord relation, string? far, string? file) =>
        new(far, relation.Kind, relation.Execution, relation.Binding, relation.Provenance, relation.Evidence.StartLine, relation.Evidence.StartColumn)
        {
            File = string.Equals(relation.OwnerFile, file, StringComparison.OrdinalIgnoreCase) ? null : relation.OwnerFile,
            Statement = Statement(relation),
            Conditions = relation.Conditions.Count == 0 ? null : relation.Conditions,
            // The written name matters when nothing was bound; otherwise the far key already names the target.
            TargetName = far is null ? relation.TargetName : null,
            UnresolvedReason = relation.UnresolvedReason,
            Detail = relation.Detail,
            RuleFile = relation.RuleFile, RuleLine = relation.RuleLine,
            Candidates = relation.Candidates.Count == 0 ? null : relation.Candidates
        };

    private static string? Statement(RelationRecord relation) =>
        relation.StatementStartLine == relation.Evidence.StartLine && relation.StatementEndLine == relation.Evidence.EndLine
            ? null : relation.StatementStartLine + "-" + relation.StatementEndLine;

    private static string? MostCommon(IEnumerable<string> files) =>
        files.GroupBy(file => file, StringComparer.OrdinalIgnoreCase).OrderByDescending(group => group.Count()).Select(group => group.Key).FirstOrDefault();
}
