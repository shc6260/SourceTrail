using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using SourceTrail.Core.Models;
using SourceTrail.Mcp.Tools;
using SourceTrail.Relations;
using Xunit;

namespace SourceTrail.Tests;

/// <summary>MCP relation tools over the fixture: refresh, path with source, one-hop relations, indexed source reads.</summary>
[Collection("Relations")]
public sealed class RelationToolsTests
{
    [Fact]
    public async Task RelationTools_PrepareTraceRelationsAndRead()
    {
        using var workspace = RelationTestWorkspace.Create();
        var relations = new RelationOptions
        {
            DatabasePath = workspace.Database,
            ProcedureWrappers = [.. RelationTestWorkspace.Wrappers.Select(rule => new WrapperRuleOptions
                { TypeFullName = rule.TypeFullName, MethodName = rule.MethodName, ArgumentIndex = rule.ArgumentIndex })]
        };
        var tools = new RelationTools(new AnalysisOptions { SolutionPath = workspace.Solution }, new DatabaseOptions { SqlFolder = workspace.Sql },
            relations, new RelationGate(), NullLogger<RelationTools>.Instance);

        // Before the first build the read tools say so instead of returning empty answers.
        var missing = Assert.Throws<McpException>(() => tools.GetRelations("Rel.App.OrderForm.btnSave_Click"));
        Assert.Contains("prepare_relation_index", missing.Message);

        var built = await tools.PrepareRelationIndex(CancellationToken.None);
        Assert.Equal("Published", built.Outcome);
        Assert.Equal("Full", built.Kind);
        Assert.Equal(2, built.WrapperRules);
        Assert.True(built.ReanalyzedCount > 0 && built.ReanalyzedSample.Count <= 20);
        Assert.Equal("NoChanges", (await tools.PrepareRelationIndex(CancellationToken.None)).Outcome);

        var answer = tools.TracePath("Rel.App.OrderForm.btnSave_Click", "Rel.Core.Repository.Save(int)", "calls");
        Assert.Equal("StaticPath", answer.Path.Status);
        Assert.NotNull(answer.Source);
        var callSite = Assert.IsType<SourceExcerpt>(answer.Source!.Items.First(item => item.Role == "CallSite"));
        Assert.False(string.IsNullOrEmpty(callSite.Text));

        var forward = tools.GetRelations("Rel.App.OrderForm.btnSave_Click", "forward");
        Assert.Equal("Ok", forward.Status);
        Assert.NotEmpty(forward.Steps);

        var read = tools.ReadIndexedSource(callSite.File, callSite.StartLine, callSite.EndLine, callSite.ContentHash);
        Assert.Equal(callSite.Text, read.Text);
        Assert.Equal("IndexedVersionChanged", tools.ReadIndexedSource(callSite.File, callSite.StartLine, callSite.EndLine, "0000").Status);

        Assert.Throws<McpException>(() => tools.TracePath("a", "b", "Everything"));
    }
}
