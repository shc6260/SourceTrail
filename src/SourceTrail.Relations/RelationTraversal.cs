namespace SourceTrail.Relations;

public enum TraversalMode
{
    /// <summary>Executable calls only (Invokes/Creates/accessor calls), plus dispatch candidates and optional rule calls.</summary>
    Calls,
    /// <summary>Calls plus event subscriptions and method-group registrations (a registration is not a call).</summary>
    CallsAndRegistrations,
    /// <summary>Inherits / ImplementsInterface / Implements / Overrides only.</summary>
    Hierarchy,
    /// <summary>Every stored relation including plain references. For impact analysis, not execution.</summary>
    AllReferences
}

public enum TraversalDirection { Forward, Backward }

/// <summary>Why one hop is allowed and how certain it is.</summary>
public static class StepNature
{
    public const string Call = "Call";
    public const string DeferredCall = "DeferredCall";
    public const string Dispatch = "DispatchCandidate";
    public const string Registration = "Registration";
    public const string Rule = "Rule";
    public const string SemanticCandidate = "SemanticCandidate";
    public const string SyntaxFallback = "SyntaxFallback";
    public const string Hierarchy = "Hierarchy";
    public const string Reference = "Reference";
}

public sealed record TraversalStep(RelationRecord Relation, string FromKey, string ToKey, string Nature, bool IsStatic);

public sealed record TraversalOptions(TraversalMode Mode = TraversalMode.Calls, bool IncludeCandidates = true, bool IncludeRules = true);

/// <summary>Single-hop expansion rules per mode and direction. Path search and get_relations both use only this.</summary>
public static class RelationTraversal
{
    private static readonly HashSet<string> MemberHierarchy = [RelationKind.Overrides, RelationKind.Implements];

    public static (IReadOnlyList<TraversalStep> Steps, IReadOnlyList<RelationRecord> Unresolved) Neighbors(
        RelationSnapshot snapshot, string node, TraversalDirection direction, TraversalOptions options)
    {
        var steps = new List<TraversalStep>();
        var unresolved = new List<RelationRecord>();
        var relations = direction == TraversalDirection.Forward ? snapshot.Outgoing(node) : snapshot.Incoming(node);
        foreach (var relation in relations)
        {
            var nature = NatureOf(relation, options);
            if (nature is null) continue;
            if (nature == StepNature.Hierarchy && options.Mode is TraversalMode.Calls or TraversalMode.CallsAndRegistrations) continue;
            bool forward = direction == TraversalDirection.Forward;
            if (relation.ToKey is not null && (forward || relation.ToKey == node))
            {
                bool isStatic = nature is StepNature.Call && relation.Binding == RelationBinding.Bound &&
                    relation.Provenance == RelationProvenance.Semantic;
                steps.Add(new(relation, relation.FromKey, relation.ToKey, nature, isStatic));
                continue;
            }
            if (relation.Candidates.Count > 0)
            {
                if (!options.IncludeCandidates) { if (forward) unresolved.Add(relation); continue; }
                foreach (var candidate in relation.Candidates.Where(candidate => forward || candidate.SymbolKey == node))
                    steps.Add(new(relation, relation.FromKey, candidate.SymbolKey,
                        candidate.Source == "Semantic" ? StepNature.SemanticCandidate : StepNature.SyntaxFallback, false));
                continue;
            }
            if (forward) unresolved.Add(relation);
        }
        // Dispatch: a call bound to a virtual/interface member may run an override/implementation (never certain).
        if (options.Mode is TraversalMode.Calls or TraversalMode.CallsAndRegistrations)
        {
            if (direction == TraversalDirection.Forward)
            {
                foreach (var relation in snapshot.Incoming(node).Where(r => MemberHierarchy.Contains(r.Kind) && r.ToKey == node))
                    steps.Add(new(relation, node, relation.FromKey, StepNature.Dispatch, false));
            }
            else
            {
                foreach (var relation in snapshot.Outgoing(node).Where(r => MemberHierarchy.Contains(r.Kind) && r.ToKey is not null))
                    steps.Add(new(relation, relation.ToKey!, node, StepNature.Dispatch, false));
            }
        }
        return (steps, unresolved);
    }

    /// <summary>Null when the relation is not traversable in this mode.</summary>
    public static string? NatureOf(RelationRecord relation, TraversalOptions options) => (options.Mode, relation.Execution) switch
    {
        (TraversalMode.Hierarchy, RelationExecution.Hierarchy) => StepNature.Hierarchy,
        (TraversalMode.Hierarchy, _) => null,
        (_, RelationExecution.Call) => StepNature.Call,
        (_, RelationExecution.DeferredCall) => StepNature.DeferredCall,
        (_, RelationExecution.RuleCall) => options.IncludeRules ? StepNature.Rule : null,
        (TraversalMode.CallsAndRegistrations, RelationExecution.NonCall) when relation.Kind is RelationKind.EventSubscribe or RelationKind.MethodGroupReference
            => StepNature.Registration,
        (TraversalMode.AllReferences, RelationExecution.NonCall) => relation.Kind is RelationKind.EventSubscribe or RelationKind.MethodGroupReference
            ? StepNature.Registration : StepNature.Reference,
        (TraversalMode.AllReferences, RelationExecution.Hierarchy) => StepNature.Hierarchy,
        (TraversalMode.Calls or TraversalMode.CallsAndRegistrations, RelationExecution.Hierarchy) => StepNature.Hierarchy,
        _ => null
    };
}
