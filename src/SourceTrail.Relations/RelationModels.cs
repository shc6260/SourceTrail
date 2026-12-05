namespace SourceTrail.Relations;

/// <summary>Relation kinds. Execution meaning is kept separately in <see cref="RelationExecution"/>.</summary>
public static class RelationKind
{
    public const string Invokes = "Invokes";
    public const string Creates = "Creates";
    public const string AccessorCall = "AccessorCall";
    public const string MethodGroupReference = "MethodGroupReference";
    public const string EventSubscribe = "EventSubscribe";
    public const string EventUnsubscribe = "EventUnsubscribe";
    public const string References = "References";
    public const string Inherits = "Inherits";
    public const string ImplementsInterface = "ImplementsInterface";
    public const string Implements = "Implements";
    public const string Overrides = "Overrides";
    public const string RuleProcedureCall = "RuleProcedureCall";
    public const string RuleAdapterCommand = "RuleAdapterCommand";
    /// <summary>Client call (proxy or contract interface) → service operation node "wcf:&lt;Action&gt;".</summary>
    public const string RuleServiceCall = "RuleServiceCall";
    /// <summary>Service operation node "wcf:&lt;Action&gt;" → server contract method (dispatch then reaches the implementation).</summary>
    public const string RuleServiceOperation = "RuleServiceOperation";
}

/// <summary>Whether a relation means code runs. Binding success is a different axis (<see cref="RelationBinding"/>).</summary>
public static class RelationExecution
{
    /// <summary>A call expression that executes when the containing statement executes.</summary>
    public const string Call = "Call";
    /// <summary>A call inside a lambda or local function: runs only if and when that code is invoked.</summary>
    public const string DeferredCall = "DeferredCall";
    /// <summary>A project-rule connection (DB wrapper, TableAdapter). Not a compiler binding.</summary>
    public const string RuleCall = "RuleCall";
    /// <summary>Reference, method group, or event subscription. Never a call by itself.</summary>
    public const string NonCall = "NonCall";
    public const string Hierarchy = "Hierarchy";
}

public static class RelationBinding
{
    /// <summary>Roslyn bound exactly one symbol.</summary>
    public const string Bound = "Bound";
    /// <summary>Roslyn returned candidate symbols (overload resolution failure, ambiguity...).</summary>
    public const string Candidates = "Candidates";
    /// <summary>Roslyn could not bind. Syntax fallback candidates may be attached; they are never bound.</summary>
    public const string Unbound = "Unbound";
    /// <summary>Rule relations are not compiler bindings.</summary>
    public const string NotApplicable = "NotApplicable";
}

public static class RelationProvenance
{
    public const string Semantic = "Semantic";
    public const string RuleProcedureWrapper = "Rule:ProcedureWrapper";
    public const string RuleTableAdapter = "Rule:TableAdapter";
    /// <summary>WCF client call to a service operation, matched by the operation's SOAP Action.</summary>
    public const string RuleWcfContract = "Rule:WcfContract";
}

public static class FileStatus
{
    public const string Analyzed = "Analyzed";
    public const string Failed = "Failed";
}

/// <summary>
/// A project-specific DB wrapper whose string argument names a stored procedure (or holds inline SQL).
/// The argument is found by <see cref="ParameterName"/> when given (all overloads with that parameter), else by position.
/// </summary>
public sealed record ProcedureWrapperRule(string TypeFullName, string MethodName, int ArgumentIndex, string? ParameterName = null);

public sealed class RelationIndexOptions
{
    public required string SolutionPath { get; init; }
    public required string DatabasePath { get; init; }
    public string? SqlFolder { get; init; }
    public IReadOnlyList<ProcedureWrapperRule> ProcedureWrappers { get; init; } = [];
    /// <summary>Test hook: called after each file analysis, before anything is written.</summary>
    public Action<string>? FileAnalyzed { get; init; }
    /// <summary>Test hook: called inside the write transaction right before commit.</summary>
    public Action? BeforeCommit { get; init; }
}

public sealed record SourceSpan(int StartLine, int StartColumn, int EndLine, int EndColumn);

public sealed record RelationRecord(
    long Id, string OwnerFile, string FromKey, string? ToKey, string Kind, string Execution, string Binding,
    string Provenance, string? TargetName, string? UnresolvedReason, SourceSpan Evidence, int StatementStartLine,
    int StatementEndLine, IReadOnlyList<string> Conditions, string? Detail, string? RuleFile, int? RuleLine,
    IReadOnlyList<RelationCandidate> Candidates, long Generation);

/// <summary>Source of a candidate: "Semantic" (Roslyn candidate symbol) or "SyntaxFallback" (same name/arity only).</summary>
public sealed record RelationCandidate(string SymbolKey, string Source);

public sealed record SymbolRecord(string Key, string Kind, string Name, string Display, string? Container,
    string? Project, bool IsSource, string? Shape);

public sealed record DeclarationRecord(string SymbolKey, string File, int StartLine, int EndLine, int? BodyStartLine, int? BodyEndLine);

public sealed record FileRecord(string Path, string Kind, string? Project, string ContentHash, string Status,
    IReadOnlyList<string> Diagnostics, long Generation);

public sealed record GenerationRecord(long Id, string Kind, string State, string StartedUtc, string? CompletedUtc,
    string ExtractorVersion, string Toolchain, string? ScopeJson, string? StatsJson, string? Error);

public sealed record ReanalysisReason(string Path, string Reason);

public sealed record RefreshResult(
    string Outcome, long PublishedGeneration, string Kind, IReadOnlyList<ReanalysisReason> Reanalyzed,
    IReadOnlyList<string> DeletedFiles, IReadOnlyList<string> ConservativeProjects,
    IReadOnlyDictionary<string, double> TimingsMs, IReadOnlyList<string> Diagnostics, string? RecoveredFrom);

public sealed class RelationIndexUnavailableException(string reason, Exception? inner = null)
    : Exception("Relation index unavailable: " + reason, inner)
{
    public string Reason { get; } = reason;
}
