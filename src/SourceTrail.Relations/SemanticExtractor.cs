using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SourceTrail.Relations;

internal sealed record RelationDraft(string FromKey, string? ToKey, string Kind, string Execution, string Binding,
    string Provenance, string? TargetName, string? UnresolvedReason, SourceSpan Evidence, int StatementStartLine,
    int StatementEndLine, IReadOnlyList<string> Conditions, string? Detail, string? RuleFile, int? RuleLine,
    IReadOnlyList<RelationCandidate> Candidates);

internal sealed record DeclarationDraft(SymbolRecord Symbol, int StartLine, int EndLine, int? BodyStartLine, int? BodyEndLine);

/// <summary>Analysis result of one file at one content hash. Contains only serializable data.</summary>
internal sealed class FileAnalysis
{
    public required string Path { get; init; }
    public required string Hash { get; init; }
    public required string Project { get; init; }
    public required string Text { get; init; }
    public string Status { get; set; } = FileStatus.Analyzed;
    public List<string> Diagnostics { get; } = [];
    public List<DeclarationDraft> Declarations { get; } = [];
    public Dictionary<string, SymbolRecord> Symbols { get; } = new(StringComparer.Ordinal);
    public List<RelationDraft> Relations { get; } = [];
    public HashSet<string> SymbolDependencies { get; } = new(StringComparer.Ordinal);
    public HashSet<string> NameDependencies { get; } = new(StringComparer.Ordinal);
    public HashSet<(string File, string Rule)> FileDependencies { get; } = [];
}

/// <summary>Extracts declarations and relations from one document with Roslyn semantic binding.</summary>
internal sealed class SemanticExtractor(Solution solution, IReadOnlyList<ProcedureWrapperRule> wrappers,
    IReadOnlySet<string>? sqlObjects)
{
    private readonly Dictionary<(string Name, int Arity), RelationCandidate[]> _fallbackCache = new();

    public async Task<FileAnalysis> AnalyzeAsync(Document document, string hash, string text, CancellationToken token)
    {
        var analysis = new FileAnalysis { Path = document.FilePath!, Hash = hash, Project = document.Project.FilePath!, Text = text };
        var model = await document.GetSemanticModelAsync(token) ?? throw new InvalidOperationException("No semantic model.");
        var root = await document.GetSyntaxRootAsync(token) ?? throw new InvalidOperationException("No syntax root.");
        foreach (var diagnostic in model.GetDiagnostics(cancellationToken: token).Where(d => d.Severity == DiagnosticSeverity.Error).Take(20))
            analysis.Diagnostics.Add(diagnostic.ToString());

        var context = new Context(analysis, model);
        foreach (var node in root.DescendantNodes())
        {
            token.ThrowIfCancellationRequested();
            switch (node)
            {
                case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax
                    or EnumMemberDeclarationSyntax:
                    Declare(context, node, model.GetDeclaredSymbol(node, token));
                    if (node is BaseTypeDeclarationSyntax { BaseList: { } baseList } type) AddBaseTypes(context, type, baseList);
                    if (node is MemberDeclarationSyntax and not BaseTypeDeclarationSyntax) AddMemberHierarchy(context, node, model.GetDeclaredSymbol(node, token));
                    if (node is MethodDeclarationSyntax { Parent: InterfaceDeclarationSyntax } operation)
                        DeclareServiceOperation(context, operation, model.GetDeclaredSymbol(operation, token));
                    break;
                case AccessorDeclarationSyntax { Parent.Parent: PropertyDeclarationSyntax or IndexerDeclarationSyntax } accessor:
                    // get and set are separate execution nodes; the property itself stays the declaration/reference node.
                    Declare(context, accessor, model.GetDeclaredSymbol(accessor, token));
                    AddMemberHierarchy(context, accessor, model.GetDeclaredSymbol(accessor, token));
                    break;
                case ArrowExpressionClauseSyntax { Parent: PropertyDeclarationSyntax or IndexerDeclarationSyntax } arrow:
                    var getter = (model.GetDeclaredSymbol(arrow.Parent!, token) as IPropertySymbol)?.GetMethod;
                    Declare(context, arrow, getter);
                    AddMemberHierarchy(context, arrow, getter);
                    break;
                case VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax } variable:
                    Declare(context, variable, model.GetDeclaredSymbol(variable, token));
                    break;
                case InvocationExpressionSyntax invocation:
                    await AddInvocationAsync(context, invocation, token);
                    break;
                case BaseObjectCreationExpressionSyntax creation:
                    await AddCreationAsync(context, creation, token);
                    break;
                case ConstructorInitializerSyntax initializer:
                    AddBound(context, initializer, model.GetSymbolInfo(initializer, token), RelationKind.Invokes, initializer.ThisOrBaseKeyword.Text);
                    break;
                case AssignmentExpressionSyntax assignment when assignment.Right is AnonymousFunctionExpressionSyntax &&
                    assignment.Kind() is SyntaxKind.AddAssignmentExpression or SyntaxKind.SubtractAssignmentExpression &&
                    model.GetSymbolInfo(assignment.Left, token).Symbol is IEventSymbol @event:
                    AddUnresolved(context, assignment, assignment.IsKind(SyntaxKind.AddAssignmentExpression) ? RelationKind.EventSubscribe : RelationKind.EventUnsubscribe,
                        RelationExecution.NonCall, RelationBinding.Bound, @event.Name, "LambdaHandler", "event " + SymbolKeys.Key(@event));
                    break;
                case SimpleNameSyntax name:
                    AddNameUse(context, name, token);
                    break;
            }
        }
        return analysis;
    }

    private sealed class Context(FileAnalysis analysis, SemanticModel model)
    {
        public FileAnalysis Analysis { get; } = analysis;
        public SemanticModel Model { get; } = model;
        public HashSet<(string, string?, string, int, int)> Seen { get; } = [];
    }

    // Declarations -----------------------------------------------------------------------------------------------

    private static void Declare(Context context, SyntaxNode node, ISymbol? symbol)
    {
        if (symbol is null || Record(context, symbol) is not { } record) return;
        var span = node.GetLocation().GetLineSpan();
        var body = node switch
        {
            BaseMethodDeclarationSyntax m => (SyntaxNode?)m.Body ?? m.ExpressionBody,
            PropertyDeclarationSyntax p => (SyntaxNode?)p.AccessorList ?? p.ExpressionBody,
            IndexerDeclarationSyntax i => (SyntaxNode?)i.AccessorList ?? i.ExpressionBody,
            EventDeclarationSyntax e => e.AccessorList,
            AccessorDeclarationSyntax a => (SyntaxNode?)a.Body ?? a.ExpressionBody,
            ArrowExpressionClauseSyntax arrow => arrow,
            _ => null
        };
        var bodySpan = body?.GetLocation().GetLineSpan();
        context.Analysis.Declarations.Add(new(record, span.StartLinePosition.Line + 1, span.EndLinePosition.Line + 1,
            bodySpan is null ? null : bodySpan.Value.StartLinePosition.Line + 1, bodySpan is null ? null : bodySpan.Value.EndLinePosition.Line + 1));
        context.Analysis.SymbolDependencies.Add(record.Key);
        context.Analysis.NameDependencies.Add(record.Name);
    }

    private static SymbolRecord? Record(Context context, ISymbol symbol)
    {
        symbol = SymbolKeys.Normalize(symbol);
        var key = SymbolKeys.Key(symbol);
        if (key is null) return null;
        if (context.Analysis.Symbols.TryGetValue(key, out var existing)) return existing;
        bool isSource = symbol.Locations.Any(location => location.IsInSource);
        var record = new SymbolRecord(key, SymbolKeys.Kind(symbol), SymbolKeys.Name(symbol), SymbolKeys.Display(symbol),
            symbol.ContainingSymbol is { } container ? SymbolKeys.Key(container) : null,
            isSource ? symbol.ContainingAssembly?.Name : null, isSource, isSource ? SymbolKeys.Shape(symbol) : null);
        context.Analysis.Symbols[key] = record;
        return record;
    }

    // Hierarchy --------------------------------------------------------------------------------------------------

    private static void AddBaseTypes(Context context, BaseTypeDeclarationSyntax type, BaseListSyntax baseList)
    {
        if (context.Model.GetDeclaredSymbol(type) is not INamedTypeSymbol declared) return;
        foreach (var baseType in baseList.Types)
        {
            if (context.Model.GetTypeInfo(baseType.Type).Type is not INamedTypeSymbol target || target.TypeKind == TypeKind.Error)
            {
                AddRelation(context, declared, null, baseType, RelationKind.Inherits, RelationExecution.Hierarchy, RelationBinding.Unbound,
                    RelationProvenance.Semantic, baseType.Type.ToString(), "UnboundBaseType", null, null, null, []);
                continue;
            }
            var kind = target.TypeKind == TypeKind.Interface && declared.TypeKind != TypeKind.Interface
                ? RelationKind.ImplementsInterface : RelationKind.Inherits;
            AddRelation(context, declared, target, baseType, kind, RelationExecution.Hierarchy, RelationBinding.Bound,
                RelationProvenance.Semantic, target.Name, null, null, null, null, []);
        }
    }

    private static void AddMemberHierarchy(Context context, SyntaxNode node, ISymbol? member)
    {
        if (member is null || member.ContainingType is not { } type) return;
        ISymbol? overridden = member switch
        {
            IMethodSymbol m => m.OverriddenMethod,
            IPropertySymbol p => p.OverriddenProperty,
            IEventSymbol e => e.OverriddenEvent,
            _ => null
        };
        var anchor = AnchorOf(node);
        if (overridden is not null)
            AddRelation(context, member, overridden, anchor, RelationKind.Overrides, RelationExecution.Hierarchy, RelationBinding.Bound,
                RelationProvenance.Semantic, overridden.Name, null, null, null, null, []);
        foreach (var @interface in type.AllInterfaces)
            foreach (var interfaceMember in @interface.GetMembers())
                if (SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(interfaceMember), member))
                    AddRelation(context, member, interfaceMember, anchor, RelationKind.Implements, RelationExecution.Hierarchy,
                        RelationBinding.Bound, RelationProvenance.Semantic, interfaceMember.Name, null, null, null, null, []);
    }

    private static SyntaxNode AnchorOf(SyntaxNode node) => node switch
    {
        MethodDeclarationSyntax m => m.ParameterList,
        PropertyDeclarationSyntax p => p.Type,
        EventDeclarationSyntax e => e.Type,
        _ => node
    };

    // Calls ------------------------------------------------------------------------------------------------------

    private async Task AddInvocationAsync(Context context, InvocationExpressionSyntax invocation, CancellationToken token)
    {
        if (invocation.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" } &&
            context.Model.GetConstantValue(invocation, token).HasValue) return;
        var info = context.Model.GetSymbolInfo(invocation, token);
        var name = InvokedName(invocation.Expression);
        if (info.Symbol is IMethodSymbol method)
        {
            if (method.MethodKind == MethodKind.LocalFunction) return;
            if (method.MethodKind == MethodKind.DelegateInvoke)
            {
                AddUnresolved(context, invocation, RelationKind.Invokes, ExecutionOf(invocation), RelationBinding.Bound, name,
                    "DelegateInvocation", "delegate " + method.ContainingType.ToDisplayString());
                return;
            }
            AddBound(context, invocation, info, RelationKind.Invokes, name);
            await AddRulesAsync(context, invocation, method, token);
            return;
        }
        await AddUnboundAsync(context, invocation, info, RelationKind.Invokes, name, invocation.ArgumentList.Arguments.Count, token);
    }

    private async Task AddCreationAsync(Context context, BaseObjectCreationExpressionSyntax creation, CancellationToken token)
    {
        var info = context.Model.GetSymbolInfo(creation, token);
        // new EventHandler(this.OnClick) creates a delegate, not an object: the method group or lambda inside is
        // recorded by its own syntax (registration/method group); Roslyn binds no constructor here.
        if (info.Symbol is IMethodSymbol { ContainingType.TypeKind: TypeKind.Delegate } ||
            context.Model.GetTypeInfo(creation, token).Type?.TypeKind == TypeKind.Delegate) return;
        var name = creation is ObjectCreationExpressionSyntax explicitCreation ? explicitCreation.Type.ToString() : "new()";
        if (info.Symbol is IMethodSymbol) { AddBound(context, creation, info, RelationKind.Creates, name); return; }
        await AddUnboundAsync(context, creation, info, RelationKind.Creates, name, creation.ArgumentList?.Arguments.Count ?? 0, token);
    }

    private static void AddBound(Context context, SyntaxNode node, SymbolInfo info, string kind, string name)
    {
        if (info.Symbol is null)
        {
            AddUnresolved(context, node, kind, ExecutionOf(node), RelationBinding.Unbound, name, "Unbound", null);
            return;
        }
        if (Owner(context, node) is not { } owner) return;
        AddRelation(context, owner, info.Symbol, node, kind, ExecutionOf(node), RelationBinding.Bound, RelationProvenance.Semantic,
            name, null, null, null, null, []);
    }

    private async Task AddUnboundAsync(Context context, SyntaxNode node, SymbolInfo info, string kind, string name, int arity,
        CancellationToken token)
    {
        if (Owner(context, node) is not { } owner) return;
        context.Analysis.NameDependencies.Add(name);
        if (info.CandidateSymbols.Length > 0)
        {
            var candidates = info.CandidateSymbols.Select(symbol => Record(context, symbol)).OfType<SymbolRecord>()
                .Select(record => new RelationCandidate(record.Key, "Semantic")).Distinct().ToArray();
            foreach (var candidate in candidates) context.Analysis.SymbolDependencies.Add(candidate.SymbolKey);
            AddRelation(context, owner, null, node, kind, ExecutionOf(node), RelationBinding.Candidates, RelationProvenance.Semantic,
                name, "CandidateReason:" + info.CandidateReason, null, null, null, candidates);
            return;
        }
        var fallback = await SyntaxFallbackAsync(context, name, arity, token);
        AddRelation(context, owner, null, node, kind, ExecutionOf(node), RelationBinding.Unbound, RelationProvenance.Semantic,
            name, "Unbound", null, null, null, fallback);
    }

    /// <summary>Same-name, compatible-arity source declarations. Used only as unbound hints, never as bindings.</summary>
    private async Task<RelationCandidate[]> SyntaxFallbackAsync(Context context, string name, int arity, CancellationToken token)
    {
        if (!_fallbackCache.TryGetValue((name, arity), out var cached))
        {
            var found = await SymbolFinder.FindSourceDeclarationsAsync(solution, name, ignoreCase: false, SymbolFilter.Member, token);
            cached = found.OfType<IMethodSymbol>().Where(method => Compatible(method, arity))
                .Select(SymbolKeys.Key).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Select(key => new RelationCandidate(key, "SyntaxFallback")).ToArray();
            _fallbackCache[(name, arity)] = cached;
        }
        foreach (var candidate in cached) context.Analysis.SymbolDependencies.Add(candidate.SymbolKey);
        return cached;
    }

    private static bool Compatible(IMethodSymbol method, int arity)
    {
        int required = method.Parameters.Count(parameter => !parameter.IsOptional && !parameter.IsParams);
        int total = method.Parameters.Any(parameter => parameter.IsParams) ? int.MaxValue : method.Parameters.Length;
        if (method.IsExtensionMethod) { required--; total = total == int.MaxValue ? total : total - 1; }
        return arity >= required && arity <= total;
    }

    private static void AddUnresolved(Context context, SyntaxNode node, string kind, string execution, string binding, string name,
        string reason, string? detail)
    {
        if (Owner(context, node) is not { } owner) return;
        context.Analysis.NameDependencies.Add(name);
        AddRelation(context, owner, null, node, kind, execution, binding, RelationProvenance.Semantic, name, reason, detail, null, null, []);
    }

    // Names: method groups, event subscriptions, references --------------------------------------------------

    private static void AddNameUse(Context context, SimpleNameSyntax name, CancellationToken token)
    {
        context.Analysis.NameDependencies.Add(name.Identifier.ValueText);
        var info = context.Model.GetSymbolInfo(name, token);
        var symbol = info.Symbol ?? (info.CandidateReason == CandidateReason.MemberGroup && info.CandidateSymbols.Length == 1
            ? info.CandidateSymbols[0] : null);
        foreach (var bound in info.CandidateSymbols.Append(info.Symbol).OfType<ISymbol>())
            if (SymbolKeys.Key(bound) is { } key) { context.Analysis.SymbolDependencies.Add(key); Record(context, bound); }
        if (symbol is null || InsideNameof(name)) return;
        SyntaxNode expression = name.Parent switch
        {
            MemberAccessExpressionSyntax access when access.Name == name => access,
            MemberBindingExpressionSyntax binding when binding.Name == name => binding,
            _ => name
        };
        switch (symbol)
        {
            case IMethodSymbol method:
                if (IsInvoked(expression) || method.MethodKind is MethodKind.LocalFunction or MethodKind.Constructor) return;
                if (EventAssignment(context, expression, token) is { } subscription)
                    AddRelation(context, OwnerOrNull(context, name), method, expression,
                        subscription.Assignment.IsKind(SyntaxKind.AddAssignmentExpression) ? RelationKind.EventSubscribe : RelationKind.EventUnsubscribe,
                        RelationExecution.NonCall, RelationBinding.Bound, RelationProvenance.Semantic, method.Name, null,
                        "event " + SymbolKeys.Key(subscription.Event), null, null, []);
                else
                    AddRelation(context, OwnerOrNull(context, name), method, expression, RelationKind.MethodGroupReference,
                        RelationExecution.NonCall, RelationBinding.Bound, RelationProvenance.Semantic, method.Name, null, null, null, null, []);
                break;
            case IPropertySymbol property:
            {
                // Link only the accessors this use runs: read -> get, write -> set, compound/increment/ref -> both.
                var owner = OwnerOrNull(context, name);
                var (reads, writes) = AccessOf(expression);
                bool inSource = property.Locations.Any(location => location.IsInSource), referenced = false;
                foreach (var (accessor, needed, label) in new[] { (property.GetMethod, reads, "get"), (property.SetMethod, writes, "set") })
                {
                    if (!needed) continue;
                    if (inSource && accessor is not null && SymbolKeys.HasExecutableBody(accessor))
                        AddRelation(context, owner, accessor, expression, RelationKind.AccessorCall, ExecutionOf(expression), RelationBinding.Bound,
                            RelationProvenance.Semantic, property.Name, null, label + " accessor with a body", null, null, []);
                    else referenced = true;
                }
                // Plain references to metadata members (control properties in Designer files...) are never traversable
                // and were most of the index; only source members are recorded as references.
                if (referenced && inSource)
                    AddRelation(context, owner, property, expression, RelationKind.References, RelationExecution.NonCall, RelationBinding.Bound,
                        RelationProvenance.Semantic, property.Name, null, null, null, null, []);
                break;
            }
            case IFieldSymbol { ContainingType.TypeKind: not TypeKind.Enum } field when IsSource(field):
                AddRelation(context, OwnerOrNull(context, name), field, expression, RelationKind.References, RelationExecution.NonCall,
                    RelationBinding.Bound, RelationProvenance.Semantic, field.Name, null, null, null, null, []);
                break;
            case IEventSymbol @event when !IsEventAssignmentTarget(expression) && IsSource(@event):
                AddRelation(context, OwnerOrNull(context, name), @event, expression, RelationKind.References, RelationExecution.NonCall,
                    RelationBinding.Bound, RelationProvenance.Semantic, @event.Name, null, null, null, null, []);
                break;
        }
    }

    private static bool IsSource(ISymbol symbol) => symbol.Locations.Any(location => location.IsInSource);

    private static bool InsideNameof(SyntaxNode node) => node.Ancestors().OfType<InvocationExpressionSyntax>()
        .Any(invocation => invocation.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" });

    /// <summary>Whether a property use reads, writes or does both (compound assignment, ++/--, ref).</summary>
    private static (bool Reads, bool Writes) AccessOf(SyntaxNode expression)
    {
        var node = expression;
        while (node.Parent is ParenthesizedExpressionSyntax parenthesized) node = parenthesized;
        return node.Parent switch
        {
            AssignmentExpressionSyntax assignment when assignment.Left == node =>
                assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) ? (false, true) : (true, true),
            PrefixUnaryExpressionSyntax unary when unary.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression => (true, true),
            PostfixUnaryExpressionSyntax unary when unary.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression => (true, true),
            ArgumentSyntax argument when argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword) => (false, true),
            ArgumentSyntax argument when argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) => (true, true),
            ArgumentSyntax { Parent: TupleExpressionSyntax tuple } when IsDeconstructionTarget(tuple) => (false, true),
            _ => (true, false)
        };
    }

    private static bool IsDeconstructionTarget(TupleExpressionSyntax tuple)
    {
        SyntaxNode node = tuple;
        while (node.Parent is ArgumentSyntax { Parent: TupleExpressionSyntax outer }) node = outer;
        return node.Parent is AssignmentExpressionSyntax assignment && assignment.Left == node &&
               assignment.IsKind(SyntaxKind.SimpleAssignmentExpression);
    }

    private static bool IsInvoked(SyntaxNode expression) =>
        expression.Parent is InvocationExpressionSyntax invocation && invocation.Expression == expression;

    private static bool IsEventAssignmentTarget(SyntaxNode expression) =>
        expression.Parent is AssignmentExpressionSyntax assignment && assignment.Left == expression &&
        assignment.Kind() is SyntaxKind.AddAssignmentExpression or SyntaxKind.SubtractAssignmentExpression;

    private static (AssignmentExpressionSyntax Assignment, IEventSymbol Event)? EventAssignment(Context context, SyntaxNode expression,
        CancellationToken token)
    {
        SyntaxNode current = expression;
        while (current.Parent is ParenthesizedExpressionSyntax or CastExpressionSyntax or ArgumentSyntax or ArgumentListSyntax
               or ObjectCreationExpressionSyntax)
            current = current.Parent;
        if (current.Parent is AssignmentExpressionSyntax assignment && assignment.Right == current &&
            assignment.Kind() is SyntaxKind.AddAssignmentExpression or SyntaxKind.SubtractAssignmentExpression &&
            context.Model.GetSymbolInfo(assignment.Left, token).Symbol is IEventSymbol @event)
            return (assignment, @event);
        return null;
    }

    // Project rules ----------------------------------------------------------------------------------------------

    private async Task AddRulesAsync(Context context, InvocationExpressionSyntax invocation, IMethodSymbol method, CancellationToken token)
    {
        var target = (IMethodSymbol)SymbolKeys.Normalize(method);
        foreach (var rule in wrappers.Where(rule => rule.MethodName == target.Name &&
            rule.TypeFullName == target.ContainingType.ToDisplayString()))
            AddWrapperRule(context, invocation, target, rule, token);
        if (target.Name == "Update" && AdapterType(target.ContainingType) is { } adapter)
            await AddAdapterRuleAsync(context, invocation, adapter, token);
        AddServiceCallRule(context, invocation, target);
    }

    private void AddWrapperRule(Context context, InvocationExpressionSyntax invocation, IMethodSymbol method, ProcedureWrapperRule rule,
        CancellationToken token)
    {
        if (Owner(context, invocation) is not { } owner) return;
        // By name: every overload that has the parameter (ExecuteUpdate puts cmdInsertText at different positions).
        var parameter = rule.ParameterName is { } parameterName
            ? method.Parameters.FirstOrDefault(p => p.Name == parameterName)
            : rule.ArgumentIndex < method.Parameters.Length ? method.Parameters[rule.ArgumentIndex] : null;
        if (parameter is null) return;
        ArgumentSyntax? argument = null;
        var arguments = invocation.ArgumentList.Arguments;
        for (int index = 0; index < arguments.Count; index++)
        {
            if (arguments[index].NameColon is { } named) { if (named.Name.Identifier.ValueText == parameter.Name) argument = arguments[index]; }
            else if (index == parameter.Ordinal && !parameter.IsParams) argument = arguments[index];
        }
        string? procedure; string detail; string? reason = null;
        string label = $"{rule.TypeFullName}.{rule.MethodName} {parameter.Name}";
        if (argument is not null)
        {
            var (resolved, isNull, via) = StringValue(context, argument.Expression, token);
            if (isNull) return; // null command text: this command is not sent
            procedure = resolved;
            detail = $"{label}: {argument.Expression}{via}";
        }
        else
        {
            if (parameter.HasExplicitDefaultValue && parameter.ExplicitDefaultValue is null) return;
            procedure = parameter.HasExplicitDefaultValue ? parameter.ExplicitDefaultValue as string : null;
            detail = $"{label} (default argument)";
        }
        if (procedure is null) reason = "NonConstantProcedureName";
        IReadOnlyList<string> conditions = RowStateOf(parameter.Name) is { } rows ? [$"rule: rows with RowState {rows} in the passed table"] : [];
        AddProcedureRule(context, owner, invocation, procedure, RelationKind.RuleProcedureCall, RelationProvenance.RuleProcedureWrapper,
            reason, detail, conditions, null, null);
    }

    private static string? RowStateOf(string parameterName) =>
        parameterName.Contains("Insert", StringComparison.OrdinalIgnoreCase) ? "Added" :
        parameterName.Contains("Update", StringComparison.OrdinalIgnoreCase) ? "Modified" :
        parameterName.Contains("Delete", StringComparison.OrdinalIgnoreCase) ? "Deleted" : null;

    /// <summary>
    /// String value of an argument: a constant, or a local assigned exactly once in its method (initializer or one plain
    /// assignment) from a constant and never passed by ref/out or incremented. IsNull: the value is the null constant.
    /// </summary>
    private static (string? Value, bool IsNull, string Via) StringValue(Context context, ExpressionSyntax expression, CancellationToken token)
    {
        var constant = context.Model.GetConstantValue(expression, token);
        if (constant.HasValue) return (constant.Value as string, constant.Value is null, "");
        if (expression is not IdentifierNameSyntax identifier ||
            context.Model.GetSymbolInfo(identifier, token).Symbol is not ILocalSymbol local ||
            local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) is not VariableDeclaratorSyntax declarator ||
            declarator.SyntaxTree != expression.SyntaxTree) return (null, false, "");
        var scope = declarator.Ancestors().FirstOrDefault(a => a is MemberDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax);
        if (scope is null) return (null, false, "");
        var sources = new List<ExpressionSyntax>();
        if (declarator.Initializer is { } initializer) sources.Add(initializer.Value);
        foreach (var node in scope.DescendantNodes())
        {
            switch (node)
            {
                case AssignmentExpressionSyntax assignment when IsLocal(context, assignment.Left, local, token):
                    if (!assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)) return (null, false, "");
                    sources.Add(assignment.Right);
                    break;
                case ArgumentSyntax byRef when byRef.RefKindKeyword.RawKind != 0 && IsLocal(context, byRef.Expression, local, token):
                    return (null, false, "");
                case PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax when node.ChildNodes().Any(child => IsLocal(context, child, local, token)):
                    return (null, false, "");
            }
        }
        if (sources.Count != 1) return (null, false, "");
        var value = context.Model.GetConstantValue(sources[0], token);
        if (!value.HasValue) return (null, false, "");
        return (value.Value as string, value.Value is null, $" (local {local.Name} = {sources[0]})");
    }

    private static bool IsLocal(Context context, SyntaxNode node, ILocalSymbol local, CancellationToken token) =>
        node is IdentifierNameSyntax name && name.Identifier.ValueText == local.Name &&
        SymbolEqualityComparer.Default.Equals(context.Model.GetSymbolInfo(name, token).Symbol, local);

    // WCF --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Client side: a call on a ClientBase&lt;T&gt; proxy, or on a [ServiceContract] interface operation, goes to the
    /// operation node "wcf:&lt;Action&gt;". The server contract declares the same node (see <see cref="DeclareServiceOperation"/>).
    /// </summary>
    private static void AddServiceCallRule(Context context, InvocationExpressionSyntax invocation, IMethodSymbol target)
    {
        var operations = new List<IMethodSymbol>();
        if (ServiceOperation(target) is not null) operations.Add(target);
        else if (ClientContract(target.ContainingType) is { } contract)
        {
            var all = contract.AllInterfaces.Prepend(contract).SelectMany(type => type.GetMembers().OfType<IMethodSymbol>())
                .Where(method => ServiceOperation(method) is not null).ToList();
            var implemented = all.Where(method => SymbolEqualityComparer.Default.Equals(
                target.ContainingType.FindImplementationForInterfaceMember(method), target)).ToList();
            if (implemented.Count > 0) operations.AddRange(implemented);
            else
            {
                var name = ClientOperationName(target.Name);
                operations.AddRange(all.Where(method => OperationName(method) == name));
            }
        }
        if (operations.Count == 0 || Owner(context, invocation) is not { } owner) return;
        foreach (var action in operations.Select(Action).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            var operation = operations.First(method => Action(method) == action);
            var location = operation.Locations.FirstOrDefault(l => l.IsInSource)?.GetLineSpan();
            if (SymbolKeys.Key(operation) is { } operationKey) context.Analysis.SymbolDependencies.Add(operationKey);
            if (location is { Path.Length: > 0 } found) context.Analysis.FileDependencies.Add((found.Path, "WcfContract"));
            AddRelation(context, owner, null, invocation, RelationKind.RuleServiceCall, RelationExecution.RuleCall, RelationBinding.NotApplicable,
                RelationProvenance.RuleWcfContract, action, null,
                $"WCF operation {operation.ContainingType.Name}.{operation.Name}, Action {action}",
                location?.Path, location is null ? null : location.Value.StartLinePosition.Line + 1, [], WcfKey(action));
        }
    }

    /// <summary>Server side: a [ServiceContract] interface operation (not a generated client proxy) declares "wcf:&lt;Action&gt;".</summary>
    private static void DeclareServiceOperation(Context context, MethodDeclarationSyntax declaration, IMethodSymbol? method)
    {
        if (method is null || ServiceOperation(method) is null || IsGeneratedProxy(method.ContainingType) ||
            Action(method) is not { } action || Record(context, method) is not { } operation) return;
        var key = WcfKey(action);
        var record = new SymbolRecord(key, "WcfOperation", OperationName(method), "WCF " + action, operation.Key, operation.Project, true,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("wcf|" + action))));
        context.Analysis.Symbols[key] = record;
        var span = declaration.GetLocation().GetLineSpan();
        context.Analysis.Declarations.Add(new(record, span.StartLinePosition.Line + 1, span.EndLinePosition.Line + 1, null, null));
        context.Analysis.SymbolDependencies.Add(key);
        context.Analysis.SymbolDependencies.Add(operation.Key);
        var evidence = new SourceSpan(span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
            span.EndLinePosition.Line + 1, span.EndLinePosition.Character + 1);
        if (!context.Seen.Add((key, operation.Key, RelationKind.RuleServiceOperation, evidence.StartLine, evidence.StartColumn))) return;
        context.Analysis.Relations.Add(new(key, operation.Key, RelationKind.RuleServiceOperation, RelationExecution.RuleCall,
            RelationBinding.NotApplicable, RelationProvenance.RuleWcfContract, action, null, evidence, evidence.StartLine, evidence.EndLine,
            [], $"WCF service contract {method.ContainingType.ToDisplayString()} receives Action {action}", null, null, []));
    }

    private static string WcfKey(string action) => "wcf:" + action;

    private static AttributeData? ServiceOperation(IMethodSymbol method) =>
        method.ContainingType is { TypeKind: TypeKind.Interface } contract && ServiceContract(contract) is not null
            ? Attribute(method, "System.ServiceModel.OperationContractAttribute") : null;

    private static AttributeData? ServiceContract(INamedTypeSymbol type) => Attribute(type, "System.ServiceModel.ServiceContractAttribute");

    private static AttributeData? Attribute(ISymbol symbol, string fullName) =>
        symbol.GetAttributes().FirstOrDefault(attribute => attribute.AttributeClass?.ToDisplayString() == fullName);

    private static string? Named(AttributeData? attribute, string name) =>
        attribute?.NamedArguments.FirstOrDefault(argument => argument.Key == name).Value.Value as string;

    private static INamedTypeSymbol? ClientContract(INamedTypeSymbol? type)
    {
        for (; type is not null; type = type.BaseType)
            if (type is { Name: "ClientBase", Arity: 1 } && type.ContainingNamespace?.ToDisplayString() == "System.ServiceModel" &&
                type.TypeArguments[0] is INamedTypeSymbol { TypeKind: TypeKind.Interface } contract) return contract;
        return null;
    }

    /// <summary>Generated proxies carry [GeneratedCode] or ServiceContract(ConfigurationName=...): they are clients, not services.</summary>
    private static bool IsGeneratedProxy(INamedTypeSymbol contract) =>
        Attribute(contract, "System.CodeDom.Compiler.GeneratedCodeAttribute") is not null ||
        Named(ServiceContract(contract), "ConfigurationName") is not null;

    /// <summary>Operation name: OperationContract.Name, else the method name without the Begin (AsyncPattern) or Async (Task) affix.</summary>
    private static string OperationName(IMethodSymbol method)
    {
        var attribute = Attribute(method, "System.ServiceModel.OperationContractAttribute");
        if (Named(attribute, "Name") is { Length: > 0 } explicitName) return explicitName;
        bool asyncPattern = attribute?.NamedArguments.Any(argument => argument.Key == "AsyncPattern" && argument.Value.Value is true) == true;
        if (asyncPattern && method.Name.StartsWith("Begin", StringComparison.Ordinal) && method.Name.Length > 5) return method.Name[5..];
        if (method.Name.EndsWith("Async", StringComparison.Ordinal) && method.Name.Length > 5 &&
            method.ReturnType.ToDisplayString().StartsWith("System.Threading.Tasks.Task", StringComparison.Ordinal))
            return method.Name[..^5];
        return method.Name;
    }

    private static string ClientOperationName(string name) =>
        name.EndsWith("Async", StringComparison.Ordinal) && name.Length > 5 ? name[..^5] :
        name.StartsWith("Begin", StringComparison.Ordinal) && name.Length > 5 ? name[5..] : name;

    /// <summary>SOAP Action: OperationContract.Action, else Namespace + contract name + "/" + operation name (WCF default).</summary>
    private static string? Action(IMethodSymbol method)
    {
        var attribute = Attribute(method, "System.ServiceModel.OperationContractAttribute");
        if (Named(attribute, "Action") is { Length: > 0 } explicitAction) return explicitAction == "*" ? null : explicitAction;
        var contract = ServiceContract(method.ContainingType);
        var ns = Named(contract, "Namespace") ?? "http://tempuri.org/";
        if (!ns.EndsWith('/')) ns += "/";
        return ns + (Named(contract, "Name") ?? method.ContainingType.Name) + "/" + OperationName(method);
    }

    private static INamedTypeSymbol? AdapterType(INamedTypeSymbol? type)
    {
        for (; type is not null && type.Locations.Any(location => location.IsInSource); type = type.BaseType)
            if (type.Name.EndsWith("TableAdapter", StringComparison.Ordinal)) return type;
        return null;
    }

    private async Task AddAdapterRuleAsync(Context context, InvocationExpressionSyntax invocation, INamedTypeSymbol adapter,
        CancellationToken token)
    {
        if (Owner(context, invocation) is not { } owner) return;
        if (SymbolKeys.Key(adapter) is { } adapterKey) context.Analysis.SymbolDependencies.Add(adapterKey);
        bool found = false;
        foreach (var reference in adapter.DeclaringSyntaxReferences)
        {
            var syntax = await reference.GetSyntaxAsync(token);
            var document = solution.GetDocument(syntax.SyntaxTree);
            if (document?.FilePath is not { } file) continue;
            context.Analysis.FileDependencies.Add((file, "TableAdapter"));
            var model = await document.GetSemanticModelAsync(token);
            if (model is null) continue;
            foreach (var assignment in syntax.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                if (assignment.Left is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "CommandText", Expression: var command }) continue;
                var commandName = command is MemberAccessExpressionSyntax access ? access.Name.Identifier.ValueText : command.ToString();
                var rows = commandName switch
                {
                    "InsertCommand" => "Added",
                    "UpdateCommand" => "Modified",
                    "DeleteCommand" => "Deleted",
                    _ => null
                };
                if (rows is null) continue;
                found = true;
                var constant = model.GetConstantValue(assignment.Right, token);
                var procedure = constant.HasValue ? constant.Value as string : null;
                var line = assignment.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                AddProcedureRule(context, owner, invocation, procedure, RelationKind.RuleAdapterCommand, RelationProvenance.RuleTableAdapter,
                    procedure is null ? "NonConstantCommandText" : null,
                    $"{adapter.Name}.Update sends rows with RowState {rows} through {commandName}",
                    [$"rule: rows with RowState {rows} in the passed table"], file, line);
            }
        }
        if (!found)
            AddRelation(context, owner, null, invocation, RelationKind.RuleAdapterCommand, RelationExecution.RuleCall, RelationBinding.NotApplicable,
                RelationProvenance.RuleTableAdapter, adapter.Name, "AdapterCommandTextNotFound", null, null, null, []);
    }

    private void AddProcedureRule(Context context, ISymbol owner, SyntaxNode node, string? procedure, string kind, string provenance,
        string? reason, string detail, IReadOnlyList<string> extraConditions, string? ruleFile, int? ruleLine)
    {
        if (procedure is not null && !ProcedureName.IsMatch(procedure))
        {
            // Inline SQL text. "EXEC name ..." still names a procedure; anything else has no SQL object to link.
            var exec = ExecProcedure.Match(procedure);
            if (exec.Success) { detail += " (inline EXEC)"; procedure = exec.Groups["name"].Value; }
            else
            {
                AddRelation(context, owner, null, node, kind, RelationExecution.RuleCall, RelationBinding.NotApplicable, provenance,
                    ShortSql(procedure), "InlineSql", detail, ruleFile, ruleLine, [], null, extraConditions);
                return;
            }
        }
        string? key = procedure is null ? null : SymbolKeys.SqlKey(procedure);
        if (key is not null)
        {
            context.Analysis.SymbolDependencies.Add(key);
            if (sqlObjects is null) reason = "SqlFolderNotConfigured";
            else if (!sqlObjects.Contains(key)) reason = "SqlObjectNotIndexed";
        }
        AddRelation(context, owner, null, node, kind, RelationExecution.RuleCall, RelationBinding.NotApplicable, provenance,
            procedure, reason, detail, ruleFile, ruleLine, [], key, extraConditions);
    }

    private const string SqlPart = @"(\[[^\]]+\]|[\w@#$]+)";
    private static readonly Regex ProcedureName =
        new(@"^\s*" + SqlPart + @"(\s*\.\s*" + SqlPart + @"){0,3}\s*;?\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex ExecProcedure =
        new(@"^\s*exec(ute)?\s+(?<name>" + SqlPart + @"(\s*\.\s*" + SqlPart + @"){0,3})(\s|;|$)",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static string ShortSql(string sql)
    {
        var collapsed = string.Join(" ", sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= 80 ? collapsed : collapsed[..77] + "...";
    }

    // Relation construction --------------------------------------------------------------------------------------

    private static ISymbol? OwnerOrNull(Context context, SyntaxNode node) => Owner(context, node);

    private static ISymbol? Owner(Context context, SyntaxNode node)
    {
        foreach (var ancestor in node.AncestorsAndSelf())
        {
            switch (ancestor)
            {
                case AccessorDeclarationSyntax { Parent.Parent: PropertyDeclarationSyntax or IndexerDeclarationSyntax } accessor:
                    return context.Model.GetDeclaredSymbol(accessor);
                case ArrowExpressionClauseSyntax { Parent: PropertyDeclarationSyntax or IndexerDeclarationSyntax } arrow:
                    return (context.Model.GetDeclaredSymbol(arrow.Parent!) as IPropertySymbol)?.GetMethod;
                case AccessorDeclarationSyntax { Parent.Parent: BasePropertyDeclarationSyntax property }:
                    return context.Model.GetDeclaredSymbol(property);
                case BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax:
                    return context.Model.GetDeclaredSymbol(ancestor);
                case VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax } variable:
                    return context.Model.GetDeclaredSymbol(variable);
                case BaseTypeDeclarationSyntax type:
                    return context.Model.GetDeclaredSymbol(type);
            }
        }
        return null;
    }

    private static bool IsDeferred(SyntaxNode node) => node.Ancestors()
        .TakeWhile(ancestor => ancestor is not MemberDeclarationSyntax)
        .Any(ancestor => ancestor is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax);

    private static string ExecutionOf(SyntaxNode node) => IsDeferred(node) ? RelationExecution.DeferredCall : RelationExecution.Call;

    private static void AddRelation(Context context, ISymbol? owner, ISymbol? target, SyntaxNode evidence, string kind, string execution,
        string binding, string provenance, string? targetName, string? reason, string? detail, string? ruleFile, int? ruleLine,
        IReadOnlyList<RelationCandidate> candidates, string? targetKey = null, IReadOnlyList<string>? extraConditions = null)
    {
        if (owner is null || Record(context, owner) is not { } from) return;
        string? toKey = targetKey;
        if (target is not null)
        {
            if (Record(context, target) is not { } to) { reason ??= "TargetHasNoStableKey"; }
            else toKey = to.Key;
        }
        if (toKey is not null) context.Analysis.SymbolDependencies.Add(toKey);
        var span = evidence.GetLocation().GetLineSpan();
        var statement = StatementOf(evidence).GetLocation().GetLineSpan();
        var evidenceSpan = new SourceSpan(span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
            span.EndLinePosition.Line + 1, span.EndLinePosition.Character + 1);
        if (!context.Seen.Add((from.Key, toKey ?? targetName, kind, evidenceSpan.StartLine, evidenceSpan.StartColumn))) return;
        var conditions = Conditions(evidence).Concat(extraConditions ?? []).ToArray();
        context.Analysis.Relations.Add(new(from.Key, toKey, kind, execution, binding, provenance, targetName, reason, evidenceSpan,
            statement.StartLinePosition.Line + 1, statement.EndLinePosition.Line + 1, conditions, detail, ruleFile, ruleLine, candidates));
    }

    private static SyntaxNode StatementOf(SyntaxNode node)
    {
        foreach (var ancestor in node.AncestorsAndSelf())
        {
            if (ancestor is StatementSyntax and not BlockSyntax) return ancestor;
            if (ancestor is ArrowExpressionClauseSyntax or EqualsValueClauseSyntax or BaseTypeSyntax or ConstructorInitializerSyntax) return ancestor;
            if (ancestor is MemberDeclarationSyntax) return node;
        }
        return node;
    }

    /// <summary>Enclosing branch, loop, null-check and deferred-execution context, outermost first. Text is verbatim (whitespace collapsed).</summary>
    private static List<string> Conditions(SyntaxNode node)
    {
        var conditions = new List<string>();
        for (SyntaxNode child = node, parent = node.Parent!; parent is not null && parent is not MemberDeclarationSyntax;
             child = parent, parent = parent.Parent!)
        {
            string? condition = parent switch
            {
                IfStatementSyntax ifStatement when child == ifStatement.Statement => "if (" + ifStatement.Condition + ")",
                ElseClauseSyntax { Parent: IfStatementSyntax ifStatement } => "else of if (" + ifStatement.Condition + ")",
                SwitchSectionSyntax section => "switch section " + string.Join(" ", section.Labels),
                SwitchExpressionArmSyntax arm when child != arm.Pattern => "switch arm " + arm.Pattern,
                ConditionalExpressionSyntax conditional when child == conditional.WhenTrue => "when (" + conditional.Condition + ")",
                ConditionalExpressionSyntax conditional when child == conditional.WhenFalse => "when not (" + conditional.Condition + ")",
                ConditionalAccessExpressionSyntax access when child == access.WhenNotNull => "when not null: " + access.Expression,
                BinaryExpressionSyntax binary when child == binary.Right && binary.Kind() is SyntaxKind.LogicalAndExpression =>
                    "only if: " + binary.Left,
                BinaryExpressionSyntax binary when child == binary.Right && binary.Kind() is SyntaxKind.LogicalOrExpression =>
                    "only if not: " + binary.Left,
                BinaryExpressionSyntax binary when child == binary.Right && binary.Kind() is SyntaxKind.CoalesceExpression =>
                    "only if null: " + binary.Left,
                WhileStatementSyntax loop when child == loop.Statement => "loop while (" + loop.Condition + ")",
                DoStatementSyntax loop when child == loop.Statement => "loop do-while (" + loop.Condition + ")",
                ForStatementSyntax loop when child == loop.Statement => "loop for (" + loop.Condition + ")",
                ForEachStatementSyntax loop when child == loop.Statement => "loop foreach (" + loop.Identifier + " in " + loop.Expression + ")",
                CatchClauseSyntax catchClause => "catch " + catchClause.Declaration,
                AnonymousFunctionExpressionSyntax => "deferred: inside lambda",
                LocalFunctionStatementSyntax local => "deferred: inside local function " + local.Identifier,
                _ => null
            };
            if (condition is not null) conditions.Add(string.Join(" ", condition.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        }
        conditions.Reverse();
        return conditions;
    }

    private static string InvokedName(ExpressionSyntax expression) => expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
        SimpleNameSyntax name => name.Identifier.ValueText,
        _ => expression.ToString()
    };
}
