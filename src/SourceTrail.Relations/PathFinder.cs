using System.Diagnostics;

namespace SourceTrail.Relations;

public enum PathStrategy
{
    /// <summary>Breadth-first from the start only.</summary>
    Forward,
    /// <summary>Breadth-first from both ends, always expanding the smaller frontier.</summary>
    Bidirectional
}

public sealed record PathRequest(string Start, string Target, TraversalMode Mode = TraversalMode.Calls,
    bool IncludeCandidates = true, bool IncludeRules = true, int MaxDepth = 16, int MaxVisited = 2000, int TimeBudgetMs = 10000,
    PathStrategy Strategy = PathStrategy.Bidirectional);

public sealed record PathStep(int Index, string FromKey, string FromDisplay, string ToKey, string ToDisplay, string Nature, bool IsStatic,
    RelationRecord Relation);

/// <summary>Something the search could not see through. Kind: Unresolved, External, Unanalyzed, NotIndexed, PossibleUnresolvedCaller.</summary>
public sealed record SearchBoundary(string Node, string Kind, string Detail, RelationRecord? Relation);

public sealed record PathResult(
    string Status, long Generation, string GenerationState, SymbolRecord? Start, SymbolRecord? Target,
    IReadOnlyList<SymbolRecord> StartCandidates, IReadOnlyList<SymbolRecord> TargetCandidates,
    IReadOnlyList<PathStep> Steps, IReadOnlyList<string> StopReasons, IReadOnlyList<SearchBoundary> Boundaries,
    IReadOnlyList<string> Frontier, int FrontierCount, int Visited, double ElapsedMs, string Notice);

/// <summary>
/// Path search over stored relations only (no analysis). Two passes: static call edges only, then every edge the mode allows.
/// Status: StaticPath, CandidatePath, NoPathInAnalyzedScope, NotFound (with reasons), StartNotFound/TargetNotFound/…Ambiguous.
/// </summary>
public static class PathFinder
{
    public const string Notice = "Static source relations from one index generation. A path is not proof of runtime execution.";

    public static PathResult Find(RelationSnapshot snapshot, PathRequest request)
    {
        var watch = Stopwatch.StartNew();
        var starts = snapshot.FindSymbols(request.Start);
        var targets = snapshot.FindSymbols(request.Target);
        PathResult Early(string status) => new(status, snapshot.Generation, snapshot.GenerationState, null, null, starts, targets, [], [], [], [], 0, 0,
            watch.Elapsed.TotalMilliseconds, Notice);
        if (starts.Count == 0) return Early("StartNotFound");
        if (starts.Count > 1) return Early("StartAmbiguous");
        if (targets.Count == 0) return Early("TargetNotFound");
        if (targets.Count > 1) return Early("TargetAmbiguous");
        var start = starts[0]; var target = targets[0];
        var options = new TraversalOptions(request.Mode, request.IncludeCandidates, request.IncludeRules);

        var staticPass = Search(snapshot, start.Key, target.Key, options, request, staticOnly: true, watch);
        var pass = staticPass.Path is not null ? staticPass : Search(snapshot, start.Key, target.Key, options, request, staticOnly: false, watch);
        int visited = staticPass.Visited + (ReferenceEquals(pass, staticPass) ? 0 : pass.Visited);
        string status;
        IReadOnlyList<string> reasons = pass.StopReasons;
        if (pass.Path is not null) status = pass.Path.All(step => step.IsStatic) ? "StaticPath" : "CandidatePath";
        else if (pass.StopReasons.Count > 0) status = "NotFound";
        else
        {
            var blocking = pass.Boundaries.Where(boundary => boundary.Kind != "External").Select(boundary => boundary.Kind).Distinct().Order().ToList();
            status = blocking.Count > 0 ? "NotFound" : "NoPathInAnalyzedScope";
            reasons = blocking;
        }
        var steps = (pass.Path ?? []).Select((step, index) => new PathStep(index + 1, step.FromKey,
            snapshot.Symbol(step.FromKey)?.Display ?? step.FromKey, step.ToKey, snapshot.Symbol(step.ToKey)?.Display ?? step.ToKey,
            step.Nature, step.IsStatic, step.Relation)).ToArray();
        return new(status, snapshot.Generation, snapshot.GenerationState, start, target, starts, targets, steps, reasons,
            pass.Boundaries, pass.Frontier.Take(20).ToArray(), pass.Frontier.Count, visited, watch.Elapsed.TotalMilliseconds, Notice);
    }

    private sealed record SearchResult(List<TraversalStep>? Path, List<string> StopReasons, List<SearchBoundary> Boundaries,
        List<string> Frontier, int Visited);

    private static SearchResult Search(RelationSnapshot snapshot, string start, string target, TraversalOptions options,
        PathRequest request, bool staticOnly, Stopwatch watch)
    {
        var forwardParent = new Dictionary<string, TraversalStep?>(StringComparer.Ordinal) { [start] = null };
        var backwardParent = new Dictionary<string, TraversalStep?>(StringComparer.Ordinal) { [target] = null };
        var forwardFrontier = new List<string> { start };
        var backwardFrontier = new List<string> { target };
        int forwardDepth = 0, backwardDepth = 0, visited = 0;
        var boundaries = new List<SearchBoundary>();
        var boundaryKeys = new HashSet<(string, string, long)>();
        void AddBoundary(SearchBoundary boundary)
        {
            if (boundaryKeys.Add((boundary.Node, boundary.Kind, boundary.Relation?.Id ?? 0)) && boundaries.Count < 50) boundaries.Add(boundary);
        }
        if (start == target) return new([], [], boundaries, [], 0);
        bool bidirectional = request.Strategy == PathStrategy.Bidirectional;
        if (!bidirectional) backwardFrontier.Clear();

        while (forwardFrontier.Count > 0 && (!bidirectional || backwardFrontier.Count > 0))
        {
            if (forwardDepth + backwardDepth >= request.MaxDepth)
                return new(null, ["LimitReached:MaxDepth"], boundaries, forwardFrontier.Concat(backwardFrontier).ToList(), visited);
            bool expandForward = !bidirectional || forwardFrontier.Count <= backwardFrontier.Count;
            var frontier = expandForward ? forwardFrontier : backwardFrontier;
            var parents = expandForward ? forwardParent : backwardParent;
            var others = expandForward ? backwardParent : forwardParent;
            var next = new List<string>();
            for (int index = 0; index < frontier.Count; index++)
            {
                var node = frontier[index];
                if (++visited > request.MaxVisited)
                    return new(null, ["LimitReached:MaxVisited"], boundaries, frontier.Skip(index).Concat(next).ToList(), visited - 1);
                if (watch.ElapsedMilliseconds > request.TimeBudgetMs)
                    return new(null, ["LimitReached:TimeBudget"], boundaries, frontier.Skip(index).Concat(next).ToList(), visited - 1);
                InspectNode(snapshot, node, expandForward, AddBoundary);
                var direction = expandForward ? TraversalDirection.Forward : TraversalDirection.Backward;
                var (steps, unresolved) = RelationTraversal.Neighbors(snapshot, node, direction, options);
                foreach (var relation in unresolved)
                    AddBoundary(new(node, "Unresolved", $"{relation.Kind} {relation.TargetName}: {relation.UnresolvedReason}", relation));
                foreach (var step in steps)
                {
                    if (staticOnly && !step.IsStatic) continue;
                    var reached = expandForward ? step.ToKey : step.FromKey;
                    if (parents.ContainsKey(reached)) continue; // cycle or already reached by a shorter path
                    parents[reached] = step;
                    if (others.ContainsKey(reached) || (!bidirectional && reached == target))
                        return new(BuildPath(reached, forwardParent, backwardParent), [], boundaries, [], visited);
                    next.Add(reached);
                }
            }
            if (expandForward) { forwardFrontier = next; forwardDepth++; }
            else { backwardFrontier = next; backwardDepth++; }
        }
        return new(null, [], boundaries, [], visited);
    }

    private static void InspectNode(RelationSnapshot snapshot, string node, bool forward, Action<SearchBoundary> add)
    {
        var symbol = snapshot.Symbol(node);
        if (symbol is null) { add(new(node, "NotIndexed", "Symbol is not in this generation (for SQL: definition not indexed).", null)); return; }
        if (!symbol.IsSource) { if (forward) add(new(node, "External", "Metadata symbol; its body is not analyzed.", null)); return; }
        var declarations = snapshot.Declarations(node);
        if (declarations.Count == 0 || declarations.All(d => snapshot.File(d.File)?.Status != FileStatus.Analyzed))
            add(new(node, "Unanalyzed", "Declaring file is not analyzed in this generation.", null));
        if (!forward)
            foreach (var relation in snapshot.UnresolvedByName(symbol.Name))
                add(new(node, "PossibleUnresolvedCaller", $"{relation.Kind} '{relation.TargetName}' at {relation.OwnerFile}:{relation.Evidence.StartLine} is unresolved ({relation.UnresolvedReason}).", relation));
    }

    private static List<TraversalStep> BuildPath(string meeting, Dictionary<string, TraversalStep?> forward, Dictionary<string, TraversalStep?> backward)
    {
        var path = new List<TraversalStep>();
        for (var node = meeting; forward.TryGetValue(node, out var step) && step is not null; node = step.FromKey) path.Add(step);
        path.Reverse();
        for (var node = meeting; backward.TryGetValue(node, out var step) && step is not null; node = step.ToKey) path.Add(step);
        return path;
    }
}
