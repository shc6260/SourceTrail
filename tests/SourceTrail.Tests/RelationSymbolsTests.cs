using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SourceTrail.Core.Models;
using SourceTrail.Mcp.Tools;
using SourceTrail.Roslyn.Workspace;
using Xunit;

namespace SourceTrail.Tests;

/// <summary>
/// V2 1.0.0: compact get_relations answers, framework calls folded into a count, and find_symbol / get_symbol_overview answered
/// from the relation index with the syntax index as fallback.
/// </summary>
[Collection("Relations")]
public sealed class RelationSymbolsTests
{
    private static RelationOptions Options(RelationTestWorkspace workspace) => new()
    {
        DatabasePath = workspace.Database,
        ProcedureWrappers = [.. RelationTestWorkspace.Wrappers.Select(rule => new WrapperRuleOptions
            { TypeFullName = rule.TypeFullName, MethodName = rule.MethodName, ArgumentIndex = rule.ArgumentIndex })]
    };

    private static RelationTools Relations(RelationTestWorkspace workspace) =>
        new(new AnalysisOptions { SolutionPath = workspace.Solution }, new DatabaseOptions { SqlFolder = workspace.Sql },
            Options(workspace), new RelationGate(), NullLogger<RelationTools>.Instance);

    [Fact]
    public async Task GetRelations_StatesTheSymbolOnceAndFoldsFrameworkCalls()
    {
        using var workspace = RelationTestWorkspace.Create();
        var tools = Relations(workspace);
        await tools.PrepareRelationIndex(CancellationToken.None);

        var forward = tools.GetRelations("Rel.App.OrderForm.btnSave_Click");
        Assert.Equal("Ok", forward.Status);
        Assert.NotNull(forward.Symbol);
        Assert.NotNull(forward.File);
        var step = Assert.Single(forward.Steps);
        Assert.Contains("SaveOrder", step.Symbol);
        Assert.Null(step.File);       // same file as the answer
        Assert.Null(step.StoredFrom); // traversal equals the stored relation
        Assert.Null(forward.Candidates);
        var json = JsonSerializer.Serialize(forward, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("fromKey", json);
        Assert.DoesNotContain("\"relation\"", json);

        // new DataTable() is a framework call: counted, not listed, unless includeExternal.
        var compact = tools.GetRelations("Rel.App.OrderForm.CustomerSave");
        Assert.True(compact.ExternalOmitted > 0);
        Assert.NotNull(compact.Notice);
        Assert.DoesNotContain(compact.Steps, edge => edge.Symbol?.Contains("M:System.Data.DataTable.#ctor") == true);
        Assert.Contains(compact.Steps, edge => edge.Symbol?.Contains("CustomerTableAdapter.Update") == true);
        var full = tools.GetRelations("Rel.App.OrderForm.CustomerSave", includeExternal: true);
        Assert.Equal(0, full.ExternalOmitted);
        Assert.Contains(full.Steps, edge => edge.Symbol?.Contains("M:System.Data.DataTable.#ctor") == true);
        Assert.Equal(compact.Steps.Count + compact.ExternalOmitted, full.Steps.Count);

        // Direct ADO.NET execution stays even though DbDataAdapter has no source in the solution.
        var adapter = tools.GetRelations("Rel.Core.CustomerTableAdapter.Update");
        Assert.Contains(adapter.Steps, edge => edge.Symbol?.Contains("DataAdapter.Update") == true);

        // Compact (default): conditions once in a table, steps point at them; usual values left out. full=true keeps everything.
        var save = tools.GetRelations("Rel.Core.Repository.Save(int)");
        var rule = Assert.Single(save.Steps, edge => edge.Kind == "RuleProcedureCall");
        Assert.Null(rule.Conditions);
        Assert.NotNull(rule.If);
        Assert.Contains("if (id > 0)", rule.If!.Select(at => save.Conditions![at]));
        Assert.Null(rule.Provenance);
        Assert.Null(rule.Binding);
        Assert.Null(rule.Execution);
        Assert.Null(save.Symbol!.Shape);
        var expanded = tools.GetRelations("Rel.Core.Repository.Save(int)", full: true);
        var fullRule = Assert.Single(expanded.Steps, edge => edge.Kind == "RuleProcedureCall");
        Assert.Contains("if (id > 0)", fullRule.Conditions!);
        Assert.Equal("Rule:ProcedureWrapper", fullRule.Provenance);
        Assert.Null(fullRule.If);
        Assert.Null(expanded.Conditions);
        Assert.Equal(expanded.Steps.Count, save.Steps.Count);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.True(JsonSerializer.Serialize(save, options).Length < JsonSerializer.Serialize(expanded, options).Length);
    }

    [Fact]
    public async Task FindSymbolAndOverview_AnswerFromTheRelationIndexAndFallBack()
    {
        using var workspace = RelationTestWorkspace.Create();
        await Relations(workspace).PrepareRelationIndex(CancellationToken.None);
        var analysis = new AnalysisOptions { SolutionPath = workspace.Solution };
        using var code = new RoslynAnalyzer(new AnalysisOptions { SolutionPath = workspace.Solution, CodeCacheDirectory = Path.Combine(workspace.Root, "code-cache") });
        await code.LoadAsync(workspace.Solution, default);
        var symbols = new RelationSymbols(analysis, Options(workspace), NullLogger<RelationSymbols>.Instance);
        var tools = new AnalysisTools(code, NullLogger<AnalysisTools>.Instance, analysis, new SemaphoreSlim(1, 1),
            new SourceTrail.Mcp.ServerOptions(), relationSymbols: symbols);

        // Exact name narrowing as before; ids are relation keys.
        var save = await tools.FindSymbol("Repository.Save", default);
        Assert.Equal(2, save.Items.Count);
        Assert.All(save.Items, item => Assert.Contains('|', item.Id));
        Assert.All(save.Items, item => Assert.Equal("Rel.Core.Repository", item.ContainingType));
        Assert.Contains(save.Warnings, warning => warning.StartsWith("From the relation index"));
        Assert.Contains(save.Warnings, warning => warning.StartsWith("Exact-name declarations only"));

        // A relation key goes straight to get_relations.
        var saveInt = save.Items.Single(item => item.FullName.EndsWith("Save(int)"));
        Assert.Equal("Ok", Relations(workspace).GetRelations(saveInt.Id).Status);

        // Inherited member through bound base types.
        var inherited = await tools.FindSymbol("AuditRepository.Ping", default);
        Assert.Equal("Rel.Core.Repository", Assert.Single(inherited.Items).ContainingType);
        Assert.Contains(inherited.Warnings, warning => warning.Contains("base types"));

        // Overview by type key: members, bound base and derived types; accessors stay under their property.
        var repositoryType = (await tools.FindSymbol("Repository", default)).Items.Single(item => item.SymbolKind == "Class");
        var overview = Assert.IsType<SymbolOverview>(await tools.GetSymbolOverview(repositoryType.Id, default, detail: true));
        Assert.Contains(overview.Methods, method => method.Name == "Ping");
        Assert.Contains(overview.BaseTypes!, line => line.Contains("IRepository"));
        Assert.Equal(["Rel.App.SpecialRepository", "Rel.Core.AuditRepository"], overview.DerivedTypes!.Select(type => type.Name).Order());
        var adapterFile = workspace.PathOf("Rel.Core/CustomerTableAdapter.cs");
        var byFile = Assert.IsType<SymbolOverview>(await tools.GetSymbolOverview(adapterFile, default, detail: true));
        Assert.Contains(byFile.Properties, property => property.Name == "Adapter");
        Assert.DoesNotContain(byFile.Methods, method => method.Name.StartsWith("get_"));
        Assert.All(byFile.Methods, method => Assert.Contains('|', method.Id));

        // Syntax-index tools accept relation keys.
        var calls = await tools.FindDatabaseCalls(saveInt.Id, default);
        Assert.Contains("Save", calls.Entry.Method);
        var references = await tools.FindReferences(saveInt.Id, default);
        Assert.NotEmpty(references.Items);

        // Unknown names and files changed after indexing fall back to the syntax index (64-hex source IDs).
        Assert.DoesNotContain((await tools.FindSymbol("NoSuchDeclaration", default)).Warnings, warning => warning.StartsWith("From the relation index"));
        workspace.Replace("Rel.Core/Repository.cs", "public void UniqueTarget() { }", "public void UniqueTarget() { }\n    public void Added() { }");
        var stale = await tools.FindSymbol("Repository.Save", default);
        Assert.NotEmpty(stale.Items);
        Assert.All(stale.Items, item => Assert.DoesNotContain('|', item.Id));
        var staleOverview = Assert.IsType<SymbolOverviewBrief>(await tools.GetSymbolOverview(workspace.PathOf("Rel.Core/Repository.cs"), default));
        Assert.Contains(staleOverview.Methods, method => method.Name == "Added");
        Assert.DoesNotContain(staleOverview.Warnings, warning => warning.StartsWith("From the relation index"));
    }
}
