using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SourceTrail.Relations;

/// <summary>Serializable identities and API-shape fingerprints for Roslyn symbols.</summary>
internal static class SymbolKeys
{
    public static ISymbol Normalize(ISymbol symbol)
    {
        if (symbol is IMethodSymbol { ReducedFrom: { } reduced }) symbol = reduced;
        return symbol.OriginalDefinition;
    }

    /// <summary>Assembly name + documentation comment ID. Null for symbols without a stable ID (locals, lambdas...).</summary>
    public static string? Key(ISymbol symbol)
    {
        symbol = Normalize(symbol);
        var id = symbol.GetDocumentationCommentId();
        if (string.IsNullOrEmpty(id)) return null;
        return (symbol.ContainingAssembly?.Name ?? "?") + "|" + id;
    }

    public static string SqlKey(string procedure)
    {
        var parts = procedure.Replace("[", "").Replace("]", "").Trim().Split('.', StringSplitOptions.RemoveEmptyEntries);
        var name = parts.Length == 0 ? procedure : parts[^1];
        var schema = parts.Length >= 2 ? parts[^2] : "dbo";
        return ("sql:" + schema + "." + name).ToLowerInvariant();
    }

    public static string Kind(ISymbol symbol) => symbol switch
    {
        INamedTypeSymbol type => type.TypeKind.ToString(),
        IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } => "Constructor",
        IMethodSymbol => "Method",
        IPropertySymbol => "Property",
        IFieldSymbol => "Field",
        IEventSymbol => "Event",
        _ => symbol.Kind.ToString()
    };

    public static string Name(ISymbol symbol) => symbol is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor }
        ? symbol.ContainingType.Name : symbol.Name;

    public static string Display(ISymbol symbol) => Normalize(symbol).ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);

    /// <summary>True when this property/indexer accessor has source code that runs (not an auto or abstract accessor).</summary>
    public static bool HasExecutableBody(IMethodSymbol accessor) =>
        ((IMethodSymbol)Normalize(accessor)).DeclaringSyntaxReferences.Select(reference => reference.GetSyntax()).Any(syntax => syntax switch
        {
            AccessorDeclarationSyntax a => a.Body is not null || a.ExpressionBody is not null,
            ArrowExpressionClauseSyntax => true,
            _ => false
        });

    /// <summary>
    /// Everything about a declaration that can change how other code binds to it or what project rules read from it:
    /// signature, modifiers, constant values, default arguments, attributes, base types and accessor kind.
    /// Bodies are excluded; rule analysis that reads bodies records explicit file dependencies instead.
    /// </summary>
    public static string Shape(ISymbol symbol)
    {
        symbol = Normalize(symbol);
        var text = new StringBuilder();
        text.Append(Kind(symbol)).Append('|').Append(symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
            .Append('|').Append(symbol.DeclaredAccessibility).Append('|')
            .Append(symbol.IsStatic).Append(symbol.IsAbstract).Append(symbol.IsVirtual).Append(symbol.IsOverride)
            .Append(symbol.IsSealed).Append(symbol.IsExtern);
        foreach (var attribute in symbol.GetAttributes()) text.Append("|@").Append(attribute);
        switch (symbol)
        {
            case IMethodSymbol method:
                text.Append("|ret:").Append(method.ReturnType.ToDisplayString()).Append(method.RefKind)
                    .Append("|ext:").Append(method.IsExtensionMethod);
                foreach (var parameter in method.Parameters)
                {
                    // The name is part of the shape: named arguments bind to it.
                    text.Append("|p:").Append(parameter.Name).Append(':').Append(parameter.Type.ToDisplayString()).Append(parameter.RefKind).Append(parameter.IsParams)
                        .Append(parameter.IsOptional);
                    if (parameter.HasExplicitDefaultValue) text.Append("=").Append(Literal(parameter.ExplicitDefaultValue));
                    foreach (var attribute in parameter.GetAttributes()) text.Append("@").Append(attribute);
                }
                foreach (var typeParameter in method.TypeParameters) AppendConstraints(text, typeParameter);
                foreach (var explicitMember in method.ExplicitInterfaceImplementations) text.Append("|explicit:").Append(Key(explicitMember));
                break;
            case IFieldSymbol field:
                text.Append("|type:").Append(field.Type.ToDisplayString()).Append("|const:").Append(field.IsConst)
                    .Append("|ro:").Append(field.IsReadOnly);
                if (field.HasConstantValue) text.Append("=").Append(Literal(field.ConstantValue));
                break;
            case IPropertySymbol property:
                text.Append("|type:").Append(property.Type.ToDisplayString()).Append("|get:").Append(property.GetMethod is not null)
                    .Append("|set:").Append(property.SetMethod is not null).Append(property.SetMethod?.IsInitOnly)
                    .Append("|getexec:").Append(property.GetMethod is { } getter && HasExecutableBody(getter))
                    .Append("|setexec:").Append(property.SetMethod is { } setter && HasExecutableBody(setter));
                foreach (var parameter in property.Parameters)
                    text.Append("|p:").Append(parameter.Name).Append(':').Append(parameter.Type.ToDisplayString());
                break;
            case IEventSymbol @event:
                text.Append("|type:").Append(@event.Type.ToDisplayString());
                break;
            case INamedTypeSymbol type:
                text.Append("|kind:").Append(type.TypeKind).Append("|base:").Append(type.BaseType?.ToDisplayString());
                foreach (var @interface in type.Interfaces) text.Append("|if:").Append(@interface.ToDisplayString());
                foreach (var typeParameter in type.TypeParameters) AppendConstraints(text, typeParameter);
                break;
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static void AppendConstraints(StringBuilder text, ITypeParameterSymbol parameter)
    {
        text.Append("|tp:").Append(parameter.Name).Append(parameter.HasReferenceTypeConstraint).Append(parameter.HasValueTypeConstraint)
            .Append(parameter.HasConstructorConstraint);
        foreach (var constraint in parameter.ConstraintTypes) text.Append(':').Append(constraint.ToDisplayString());
    }

    private static string Literal(object? value) => value switch
    {
        null => "null",
        string s => "\"" + s + "\"",
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? ""
    };
}
