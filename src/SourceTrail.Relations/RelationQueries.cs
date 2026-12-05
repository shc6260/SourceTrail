namespace SourceTrail.Relations;

/// <summary>
/// Status: Ok (relations listed), NoRelationsInAnalyzedScope (declaring file analyzed, nothing matched),
/// ExternalSymbol (metadata symbol: outgoing relations are not analyzed), Unanalyzed, SymbolNotFound, SymbolAmbiguous.
/// </summary>
public sealed record RelationsResult(string Status, long Generation, string GenerationState, SymbolRecord? Symbol,
    IReadOnlyList<SymbolRecord> Candidates, TraversalDirection Direction, TraversalMode Mode, IReadOnlyList<TraversalStep> Steps,
    IReadOnlyList<RelationRecord> Unresolved, IReadOnlyList<RelationRecord> PossibleUnresolvedCallers);

public static class RelationQueries
{
    public static RelationsResult GetRelations(RelationSnapshot snapshot, string symbol, TraversalDirection direction, TraversalOptions options)
    {
        var found = snapshot.FindSymbols(symbol);
        if (found.Count != 1)
            return new(found.Count == 0 ? "SymbolNotFound" : "SymbolAmbiguous", snapshot.Generation, snapshot.GenerationState, null, found,
                direction, options.Mode, [], [], []);
        var record = found[0];
        var (steps, unresolved) = RelationTraversal.Neighbors(snapshot, record.Key, direction, options);
        var possible = direction == TraversalDirection.Backward ? snapshot.UnresolvedByName(record.Name) : [];
        string status;
        if (!record.IsSource) status = direction == TraversalDirection.Forward ? "ExternalSymbol" : steps.Count > 0 ? "Ok" : "NoRelationsInAnalyzedScope";
        else if (!record.Key.StartsWith("sql:", StringComparison.Ordinal) &&
                 snapshot.Declarations(record.Key).All(d => snapshot.File(d.File)?.Status != FileStatus.Analyzed)) status = "Unanalyzed";
        else status = steps.Count > 0 || unresolved.Count > 0 ? "Ok" : "NoRelationsInAnalyzedScope";
        return new(status, snapshot.Generation, snapshot.GenerationState, record, found, direction, options.Mode, steps, unresolved, possible);
    }
}
