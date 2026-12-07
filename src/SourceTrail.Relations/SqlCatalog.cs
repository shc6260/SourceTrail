using System.Security.Cryptography;
using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SourceTrail.Relations;

internal sealed record SqlObjectDeclaration(string Key, string Name, string Kind, int StartLine, int EndLine);

internal sealed record SqlFileSnapshot(string Path, string Hash, string Text, IReadOnlyList<SqlObjectDeclaration> Objects,
    IReadOnlyList<string> Diagnostics);

/// <summary>Reads local SQL definition files with BOM detection (SQL scripts are often UTF-16 LE). Never connects to a DB.</summary>
internal static class SqlCatalog
{
    public static async Task<SqlFileSnapshot> ReadAsync(string path, CancellationToken token)
    {
        var bytes = await File.ReadAllBytesAsync(path, token);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = await reader.ReadToEndAsync(token);
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(text), out var errors);
        var diagnostics = errors.Select(error => $"SQL parse error at {error.Line}:{error.Column}: {error.Message}").ToList();
        var objects = new List<SqlObjectDeclaration>();
        if (fragment is not null)
        {
            var visitor = new DeclarationVisitor();
            fragment.Accept(visitor);
            foreach (var (name, kind, statement) in visitor.Items)
            {
                var schema = name.SchemaIdentifier?.Value ?? "dbo";
                var objectName = name.BaseIdentifier.Value;
                var last = statement.LastTokenIndex >= 0 && fragment.ScriptTokenStream is { } tokens && statement.LastTokenIndex < tokens.Count
                    ? tokens[statement.LastTokenIndex].Line : statement.StartLine;
                objects.Add(new(SymbolKeys.SqlKey(schema + "." + objectName), schema + "." + objectName, kind, statement.StartLine, last));
            }
        }
        return new(path, hash, text, objects, diagnostics);
    }

    private sealed class DeclarationVisitor : TSqlFragmentVisitor
    {
        public readonly List<(SchemaObjectName Name, string Kind, TSqlStatement Statement)> Items = [];
        public override void ExplicitVisit(CreateProcedureStatement node) => Items.Add((node.ProcedureReference.Name, "SqlProcedure", node));
        public override void ExplicitVisit(CreateOrAlterProcedureStatement node) => Items.Add((node.ProcedureReference.Name, "SqlProcedure", node));
        public override void ExplicitVisit(AlterProcedureStatement node) => Items.Add((node.ProcedureReference.Name, "SqlProcedure", node));
        public override void ExplicitVisit(CreateFunctionStatement node) => Items.Add((node.Name, "SqlFunction", node));
        public override void ExplicitVisit(CreateOrAlterFunctionStatement node) => Items.Add((node.Name, "SqlFunction", node));
        public override void ExplicitVisit(CreateViewStatement node) => Items.Add((node.SchemaObjectName, "SqlView", node));
    }
}
