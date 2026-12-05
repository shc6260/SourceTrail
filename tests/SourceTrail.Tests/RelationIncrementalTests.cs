using System.Text;
using System.Text.Json;
using SourceTrail.Relations;
using Xunit;

namespace SourceTrail.Tests;

/// <summary>Incremental refresh: impact detection, equivalence with a full rebuild, failure handling and restart.</summary>
[Collection("Relations")]
public sealed class RelationIncrementalTests
{
    private static string File(RelationTestWorkspace workspace, string relative) => workspace.PathOf(relative);

    private static IReadOnlyList<TraversalStep> Forward(RelationTestWorkspace workspace, string symbol, TraversalMode mode = TraversalMode.Calls)
    {
        using var snapshot = workspace.Open();
        var result = RelationQueries.GetRelations(snapshot, symbol, TraversalDirection.Forward, new TraversalOptions(mode));
        Assert.True(result.Symbol is not null, symbol + ": " + result.Status);
        return result.Steps.Concat(result.Unresolved.Select(r => new TraversalStep(r, r.FromKey, r.ToKey ?? "", "Unresolved", false))).ToArray();
    }

    private static string? Reason(RefreshResult result, RelationTestWorkspace workspace, string relative) =>
        result.Reanalyzed.FirstOrDefault(r => r.Path.Equals(File(workspace, relative), StringComparison.OrdinalIgnoreCase))?.Reason;

    private static IEnumerable<string> UserFiles(RefreshResult result) =>
        result.Reanalyzed.Select(r => r.Path).Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"));

    [Fact]
    public async Task BodyOnlyChange_ReanalyzesOnlyThatFile()
    {
        using var workspace = RelationTestWorkspace.Create();
        await workspace.RefreshAsync();
        workspace.Replace("Rel.Core/Repository.cs", "public void Save(string code) => Log(code);", "public void Save(string code) => Log(code + \"!\");");
        var result = await workspace.RefreshAsync();
        Assert.Equal("Incremental", result.Kind);
        Assert.Equal([File(workspace, "Rel.Core/Repository.cs")], UserFiles(result));
        Assert.Equal("ContentChanged", Reason(result, workspace, "Rel.Core/Repository.cs"));
        Assert.Empty(result.ConservativeProjects);
        await workspace.AssertEquivalentToFullRebuildAsync();
        Assert.Equal("NoChanges", (await workspace.RefreshAsync()).Outcome);
    }

    [Fact]
    public async Task OverloadAdded_RebindsUnchangedCaller()
    {
        using var workspace = RelationTestWorkspace.Create();
        await workspace.RefreshAsync();
        Assert.Contains(Forward(workspace, "Rel.App.OrderForm.Tick(short)"), step => step.ToKey == "Rel.Core|M:Rel.Core.Repository.Ping(System.Int32)");
        workspace.Replace("Rel.Core/Repository.cs", "    public void Pong(int n) => Ping(n);", "    public void Pong(int n) => Ping(n);\n\n    public void Ping(short n) { }");
        var result = await workspace.RefreshAsync();
        Assert.NotNull(Reason(result, workspace, "Rel.App/OrderForm.cs")); // unchanged on disk, rebinding detected by dependency
        Assert.Contains(Forward(workspace, "Rel.App.OrderForm.Tick(short)"), step => step.ToKey == "Rel.Core|M:Rel.Core.Repository.Ping(System.Int16)" && step.IsStatic);
        await workspace.AssertEquivalentToFullRebuildAsync();
    }

    [Fact]
    public async Task MethodDeleted_AndFileAddedOrDeleted_UpdateDependents()
    {
        using var workspace = RelationTestWorkspace.Create();
        await workspace.RefreshAsync();
        workspace.Write("Rel.App/Unknown.cs", "namespace Rel.App;\n\ninternal static class unknown\n{\n    public static void UniqueTarget() { }\n}\n");
        var added = await workspace.RefreshAsync();
        Assert.Equal("Added", Reason(added, workspace, "Rel.App/Unknown.cs"));
        Assert.NotNull(Reason(added, workspace, "Rel.App/Broken.cs"));
        var bound = Assert.Single(Forward(workspace, "Rel.App.Broken.CallsUnknown()"));
        Assert.Equal(RelationBinding.Bound, bound.Relation.Binding);
        Assert.Equal("Rel.App|M:Rel.App.unknown.UniqueTarget", bound.ToKey);
        await workspace.AssertEquivalentToFullRebuildAsync();

        System.IO.File.Delete(File(workspace, "Rel.App/Unknown.cs"));
        var deleted = await workspace.RefreshAsync();
        Assert.Contains(File(workspace, "Rel.App/Unknown.cs"), deleted.DeletedFiles, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(RelationBinding.Unbound, Assert.Single(Forward(workspace, "Rel.App.Broken.CallsUnknown()")).Relation.Binding);
        await workspace.AssertEquivalentToFullRebuildAsync();

        workspace.Replace("Rel.Core/Repository.cs", "public void UniqueTarget() { }", "");
        var removed = await workspace.RefreshAsync();
        Assert.NotNull(Reason(removed, workspace, "Rel.App/Broken.cs"));
        var unresolved = Assert.Single(Forward(workspace, "Rel.App.Broken.CallsUnknown()"));
        Assert.Empty(unresolved.Relation.Candidates);
        await workspace.AssertEquivalentToFullRebuildAsync();
    }

    [Fact]
    public async Task BaseMemberChange_ReanalyzesDerivedTypeInAnotherFile()
    {
        using var workspace = RelationTestWorkspace.Create();
        await workspace.RefreshAsync();
        Assert.Contains(Forward(workspace, "Rel.App.SpecialRepository.Save(int)", TraversalMode.Hierarchy), step => step.Relation.Kind == RelationKind.Overrides);
        workspace.Replace("Rel.Core/Repository.cs", "public virtual void Save(int id)", "public void Save(int id)");
        var result = await workspace.RefreshAsync();
        Assert.StartsWith("SymbolChanged:", Reason(result, workspace, "Rel.App/SpecialRepository.cs"));
        Assert.DoesNotContain(Forward(workspace, "Rel.App.SpecialRepository.Save(int)", TraversalMode.Hierarchy), step => step.Relation.Kind == RelationKind.Overrides);
        await workspace.AssertEquivalentToFullRebuildAsync();
    }

    [Fact]
    public async Task ConstantDefaultArgumentAndAttributeChanges_ReanalyzeUsers()
    {
        using var workspace = RelationTestWorkspace.Create();
        await workspace.RefreshAsync();
        workspace.Replace("Rel.Core/Db.cs", "\"dbo.usp_SaveOrder\"", "\"dbo.usp_SaveOrder2\"");
        workspace.Replace("Rel.Core/Db.cs", "\"dbo.usp_DefaultJob\"", "\"dbo.usp_OtherJob\"");
        var result = await workspace.RefreshAsync();
        Assert.StartsWith("SymbolChanged:", Reason(result, workspace, "Rel.Core/Repository.cs"));
        Assert.StartsWith("SymbolChanged:", Reason(result, workspace, "Rel.App/OrderForm.cs"));
        Assert.Contains(Forward(workspace, "Rel.Core.Repository.Save(int)"), step => step.ToKey == "sql:dbo.usp_saveorder2");
        Assert.Contains(Forward(workspace, "Rel.App.OrderForm.DefaultJob()"), step => step.ToKey == "sql:dbo.usp_otherjob");
        await workspace.AssertEquivalentToFullRebuildAsync();

        workspace.Replace("Rel.Core/Repository.cs", "    public void UniqueTarget() { }", "    [System.Obsolete(\"x\")]\n    public void UniqueTarget() { }");
        var attribute = await workspace.RefreshAsync();
        Assert.StartsWith("SymbolChanged:", Reason(attribute, workspace, "Rel.App/Broken.cs"));
        await workspace.AssertEquivalentToFullRebuildAsync();
    }

    [Fact]
    public async Task RuleBodyDependency_ReanalyzesCallerWhenOnlyAdapterBodyChanges()
    {
        using var workspace = RelationTestWorkspace.Create();
        await workspace.RefreshAsync();
        workspace.Replace("Rel.Core/CustomerTableAdapter.cs", "\"dbo.usp_InsertCustomer\"", "\"dbo.usp_InsertCustomer2\"");
        var result = await workspace.RefreshAsync();
        Assert.StartsWith("RuleDependencyChanged:TableAdapter:", Reason(result, workspace, "Rel.App/OrderForm.cs"));
        Assert.Contains(Forward(workspace, "Rel.App.OrderForm.CustomerSave()"), step => step.ToKey == "sql:dbo.usp_insertcustomer2");
        await workspace.AssertEquivalentToFullRebuildAsync();
    }

    [Fact]
    public async Task ProjectSettingChange_ReanalyzesProjectAndDependentsConservatively()
    {
        using var workspace = RelationTestWorkspace.Create();
        await workspace.RefreshAsync();
        workspace.Replace("Rel.Core/Rel.Core.csproj", "<Nullable>enable</Nullable>", "<Nullable>enable</Nullable>\n    <DefineConstants>$(DefineConstants);EXTRA</DefineConstants>");
        var result = await workspace.RefreshAsync();
        Assert.Equal(2, result.ConservativeProjects.Count);
        Assert.StartsWith("ProjectSettingsChanged:Rel.Core", Reason(result, workspace, "Rel.App/OrderForm.cs"));
        Assert.StartsWith("ProjectSettingsChanged:Rel.Core", Reason(result, workspace, "Rel.Core/Db.cs"));
        await workspace.AssertEquivalentToFullRebuildAsync();
    }

    [Fact]
    public async Task SqlChanges_KeepSqlSourceInTheSameGeneration()
    {
        using var workspace = RelationTestWorkspace.Create();
        await workspace.RefreshAsync();
        var sqlFile = Path.Combine(workspace.Sql, "dbo.usp_SaveOrder.StoredProcedure.sql");
        var text = System.IO.File.ReadAllText(sqlFile, Encoding.Unicode);
        System.IO.File.WriteAllText(sqlFile, text.Replace("Saved = 1", "Saved = 2"), Encoding.Unicode);
        System.IO.File.WriteAllText(Path.Combine(workspace.Sql, "dbo.usp_UpdateCustomer.StoredProcedure.sql"),
            "CREATE PROCEDURE dbo.usp_UpdateCustomer @Id INT AS BEGIN UPDATE dbo.Customers SET Name = Name WHERE Id = @Id; END\r\n", Encoding.Unicode);
        var result = await workspace.RefreshAsync();
        Assert.DoesNotContain(UserFiles(result), path => path.EndsWith("Repository.cs", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(Reason(result, workspace, "Rel.App/OrderForm.cs")); // new SQL object resolves a rule target
        Assert.Null(Assert.Single(Forward(workspace, "Rel.App.OrderForm.CustomerSave()"), step => step.ToKey == "sql:dbo.usp_updatecustomer").Relation.UnresolvedReason);
        using (var snapshot = workspace.Open())
        {
            var path = PathFinder.Find(snapshot, new("Rel.App.OrderForm.btnSave_Click", "sql:dbo.usp_saveorder"));
            var sql = Assert.Single(SourceExcerpts.Build(snapshot, path, 100_000).Items, item => item.Role == "SqlDefinition");
            Assert.Contains("Saved = 2", sql.Text);
            Assert.True(sql.DiskMatches);
            Assert.Equal(result.PublishedGeneration, snapshot.Generation);
        }
        await workspace.AssertEquivalentToFullRebuildAsync();
    }

    [Fact]
    public async Task ChangedDisk_ReturnsIndexedTextMarkedStale_NeverNewTextForOldRelations()
    {
        using var workspace = RelationTestWorkspace.Create();
        await workspace.RefreshAsync();
        var file = File(workspace, "Rel.App/OrderForm.cs");
        var original = System.IO.File.ReadAllLines(file);
        workspace.Replace("Rel.App/OrderForm.cs", "        SaveOrder(5);", "        SaveOrder(6);");
        string oldHash;
        using (var snapshot = workspace.Open())
        {
            var path = PathFinder.Find(snapshot, new("Rel.App.OrderForm.btnSave_Click", "Rel.App.OrderForm.SaveOrder(int)"));
            var excerpts = SourceExcerpts.Build(snapshot, path, 100_000);
            Assert.True(excerpts.Stale);
            Assert.Contains(file, excerpts.StaleFiles, StringComparer.OrdinalIgnoreCase);
            var callSite = Assert.Single(excerpts.Items, item => item.Role == "CallSite");
            Assert.False(callSite.DiskMatches);
            Assert.Equal(original[callSite.StartLine - 1], callSite.Text);
            Assert.Contains("SaveOrder(5)", callSite.Text);
            oldHash = callSite.ContentHash;
        }
        await workspace.RefreshAsync();
        using (var snapshot = workspace.Open())
            Assert.Equal("IndexedVersionChanged", SourceExcerpts.Read(snapshot, file, oldHash, 1, 5, 1000).Status);
    }

    [Fact]
    public async Task CancelledOrFailedRefresh_KeepsPreviousGeneration()
    {
        using var workspace = RelationTestWorkspace.Create();
        var first = await workspace.RefreshAsync();
        workspace.Replace("Rel.App/OrderForm.cs", "        SaveOrder(5);", "        Notify();");
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workspace.RefreshAsync(fileAnalyzed: _ => cancellation.Cancel(), token: cancellation.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.RefreshAsync(beforeCommit: () => throw new InvalidOperationException("boom")));
        using (var snapshot = workspace.Open())
        {
            Assert.Equal(first.PublishedGeneration, snapshot.Generation);
            Assert.Contains(RelationQueries.GetRelations(snapshot, "Rel.App.OrderForm.btnSave_Click", TraversalDirection.Forward, new()).Steps,
                step => step.ToKey.Contains("SaveOrder"));
        }
        using (var connection = RelationStore.Connect(workspace.Database, readOnly: true))
        {
            var states = RelationStore.Query(connection, null, "SELECT state FROM generation ORDER BY id", r => r.GetString(0));
            Assert.Equal(["Published", "Cancelled", "Failed"], states);
        }
        var retried = await workspace.RefreshAsync();
        Assert.Equal("Incremental", retried.Kind);
        await workspace.AssertEquivalentToFullRebuildAsync();
    }

    [Fact]
    public async Task CorruptDatabase_IsReportedNotEmpty_AndRebuiltOnRefresh()
    {
        using var workspace = RelationTestWorkspace.Create();
        await workspace.RefreshAsync();
        System.IO.File.WriteAllBytes(workspace.Database, Encoding.ASCII.GetBytes(new string('x', 4096)));
        foreach (var suffix in new[] { "-wal", "-shm" }) System.IO.File.Delete(workspace.Database + suffix);
        var error = Assert.Throws<RelationIndexUnavailableException>(() => workspace.Open());
        Assert.StartsWith("Corrupt", error.Reason);
        var rebuilt = await workspace.RefreshAsync();
        Assert.Equal("Full", rebuilt.Kind);
        Assert.NotNull(rebuilt.RecoveredFrom);
        using var snapshot = workspace.Open();
        Assert.Equal("StaticPath", PathFinder.Find(snapshot, new("Rel.App.OrderForm.btnSave_Click", "Rel.Core.Repository.Save(int)")).Status);
    }

    /// <summary>The first completion criterion, each stage in its own process.</summary>
    [Fact]
    public void Restart_IndexQueryChangeAndRequery_AcrossProcesses()
    {
        using var workspace = RelationTestWorkspace.Create();
        var probe = Path.Combine(Path.GetDirectoryName(typeof(RelationIncrementalTests).Assembly.Location)!.Replace("SourceTrail.Tests", "RelationProbe"),
            "RelationProbe.dll");
        Assert.True(System.IO.File.Exists(probe), probe);
        JsonDocument Probe(params string[] arguments)
        {
            var (exit, output) = RelationTestWorkspace.Run("dotnet", $"\"{probe}\" " + string.Join(" ", arguments.Select(a => "\"" + a + "\"")),
                workspace.Root, TimeSpan.FromMinutes(3));
            Assert.True(exit == 0, output);
            return JsonDocument.Parse(output);
        }
        using var index = Probe("index", workspace.Solution, workspace.Database, workspace.Sql);
        Assert.Equal("Full", index.RootElement.GetProperty("Kind").GetString());

        using var trace = Probe("trace", workspace.Database, "Rel.App.FanOut.Start()", "sql:dbo.usp_saveorder", "100000");
        var path = trace.RootElement.GetProperty("path");
        Assert.Equal("CandidatePath", path.GetProperty("Status").GetString());
        Assert.NotEqual(Environment.ProcessId, trace.RootElement.GetProperty("processId").GetInt32());
        var items = trace.RootElement.GetProperty("excerpts").GetProperty("Items").EnumerateArray().ToArray();
        Assert.Contains(items, item => item.GetProperty("Role").GetString() == "CallSite" && item.GetProperty("Text").GetString()!.Contains("_repo.Save(id);"));

        workspace.Replace("Rel.App/OrderForm.cs", "        _repo.Save(id);", "        _repo.Save(id + 1);");
        using var refresh = Probe("index", workspace.Solution, workspace.Database, workspace.Sql);
        Assert.Equal("Incremental", refresh.RootElement.GetProperty("Kind").GetString());
        Assert.Equal(2, refresh.RootElement.GetProperty("PublishedGeneration").GetInt64());

        using var again = Probe("trace", workspace.Database, "Rel.App.FanOut.Start()", "sql:dbo.usp_saveorder", "100000");
        Assert.Equal(2, again.RootElement.GetProperty("path").GetProperty("Generation").GetInt64());
        var updated = again.RootElement.GetProperty("excerpts").GetProperty("Items").EnumerateArray().ToArray();
        Assert.Contains(updated, item => item.GetProperty("Text").GetString()!.Contains("_repo.Save(id + 1);"));
        Assert.DoesNotContain(updated, item => item.GetProperty("Text").GetString()!.Contains("_repo.Save(id);"));
    }
}
