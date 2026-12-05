using SourceTrail.Relations;
using Xunit;

namespace SourceTrail.Tests;

public sealed class RelationIndexFixture : IAsyncLifetime
{
    internal RelationTestWorkspace Workspace { get; private set; } = null!;
    public RefreshResult Result { get; private set; } = null!;
    public async Task InitializeAsync()
    {
        Workspace = RelationTestWorkspace.Create();
        Result = await Workspace.RefreshAsync();
    }
    public Task DisposeAsync() { Workspace.Dispose(); return Task.CompletedTask; }
}

/// <summary>Read-only checks against one full semantic index of the Relations fixture.</summary>
[Collection("Relations")]
public sealed class RelationIndexTests(RelationIndexFixture fixture) : IClassFixture<RelationIndexFixture>
{
    private RelationTestWorkspace Workspace => fixture.Workspace;

    private static RelationsResult Relations(RelationSnapshot snapshot, string symbol, TraversalDirection direction,
        TraversalMode mode = TraversalMode.Calls, bool candidates = true)
    {
        var result = RelationQueries.GetRelations(snapshot, symbol, direction, new TraversalOptions(mode, candidates));
        Assert.True(result.Symbol is not null, $"{symbol}: {result.Status} ({string.Join(", ", result.Candidates.Select(c => c.Display))})");
        return result;
    }

    [Fact]
    public void ConcurrentReaders_DoNotRepeatQuickCheck()
    {
        using (Workspace.Open()) { } // validated once (or already by an earlier test)
        var before = RelationStore.QuickChecks;
        // A second reader opens while the first holds the WAL open (an empty -wal exists), then a lone reader after both closed.
        using (var first = Workspace.Open())
        using (var second = Workspace.Open())
            Assert.Equal(first.Generation, second.Generation);
        using (Workspace.Open()) { }
        Assert.Equal(before, RelationStore.QuickChecks);
    }

    [Fact]
    public void RestartedProcess_SkipsQuickCheckForUnchangedIndex_AndChecksAChangedOne()
    {
        using (Workspace.Open()) { } // validated, stamp written beside the database
        Assert.True(System.IO.File.Exists(Workspace.Database + ".validated"));
        var before = RelationStore.QuickChecks;
        RelationStore.ForgetValidatedInProcess(); // as after a server restart
        using (Workspace.Open()) { }
        Assert.Equal(before, RelationStore.QuickChecks);

        // A stamp that no longer matches the database (rebuilt or changed) means a full check again.
        System.IO.File.WriteAllText(Workspace.Database + ".validated", "stale");
        RelationStore.ForgetValidatedInProcess();
        using (Workspace.Open()) { }
        Assert.Equal(before + 1, RelationStore.QuickChecks);
        using (Workspace.Open()) { }
        Assert.Equal(before + 1, RelationStore.QuickChecks);
    }

    [Fact]
    public void FirstIndex_IsPublishedFullGeneration()
    {
        Assert.Equal("Published", fixture.Result.Outcome);
        Assert.Equal("Full", fixture.Result.Kind);
        using var snapshot = Workspace.Open();
        Assert.Equal(fixture.Result.PublishedGeneration, snapshot.Generation);
        Assert.Equal("Published", snapshot.GenerationState);
    }

    [Fact]
    public void Overloads_BindToDistinctMethods()
    {
        using var snapshot = Workspace.Open();
        var calls = Relations(snapshot, "Rel.App.OrderForm.SaveOrder(int)", TraversalDirection.Forward).Steps;
        Assert.Contains(calls, step => step.ToKey == "Rel.Core|M:Rel.Core.Repository.Save(System.Int32)" && step.IsStatic);
        Assert.Contains(calls, step => step.ToKey == "Rel.Core|M:Rel.Core.Repository.Save(System.String)" && step.IsStatic);
        Assert.All(calls, step => Assert.Equal(RelationBinding.Bound, step.Relation.Binding));
        Assert.Equal("StaticPath", PathFinder.Find(snapshot, new("Rel.App.OrderForm.btnSave_Click", "Rel.Core.Repository.Save(int)")).Status);
        Assert.Equal("StartAmbiguous", PathFinder.Find(snapshot, new("Rel.Core.Repository.Save", "Rel.App.OrderForm.SaveOrder(int)")).Status);
    }

    [Fact]
    public void BindingAndExecution_AreSeparate_ForDelegatesAndEvents()
    {
        using var snapshot = Workspace.Open();
        var constructor = Relations(snapshot, "Rel.App.OrderForm.OrderForm()", TraversalDirection.Forward, TraversalMode.AllReferences).Steps;
        var subscribe = Assert.Single(constructor, step => step.Relation.Kind == RelationKind.EventSubscribe);
        Assert.Equal(RelationBinding.Bound, subscribe.Relation.Binding);
        Assert.Equal(RelationExecution.NonCall, subscribe.Relation.Execution);
        Assert.EndsWith("OnSaved(System.Object,System.EventArgs)", subscribe.ToKey);

        var group = Assert.Single(Relations(snapshot, "Rel.App.OrderForm.GetNotifier()", TraversalDirection.Forward, TraversalMode.AllReferences).Steps);
        Assert.Equal(RelationKind.MethodGroupReference, group.Relation.Kind);
        Assert.Equal(RelationExecution.NonCall, group.Relation.Execution);

        var later = Relations(snapshot, "Rel.App.OrderForm.RunLater()", TraversalDirection.Forward);
        var deferred = Assert.Single(later.Steps);
        Assert.Equal(RelationExecution.DeferredCall, deferred.Relation.Execution);
        Assert.Equal(StepNature.DeferredCall, deferred.Nature);
        Assert.False(deferred.IsStatic);
        Assert.Contains("deferred: inside lambda", deferred.Relation.Conditions);
        Assert.Contains(later.Unresolved, relation => relation.UnresolvedReason == "DelegateInvocation");
    }

    [Fact]
    public void TraversalModes_AllowOnlyTheirRelations()
    {
        using var snapshot = Workspace.Open();
        // Calls: a subscription is not a call, so the constructor does not reach the handler's callee.
        Assert.Equal("NoPathInAnalyzedScope", PathFinder.Find(snapshot, new("Rel.App.OrderForm.OrderForm()", "Rel.App.OrderForm.Notify()")).Status);
        var registered = PathFinder.Find(snapshot, new("Rel.App.OrderForm.OrderForm()", "Rel.App.OrderForm.Notify()", TraversalMode.CallsAndRegistrations));
        Assert.Equal("CandidatePath", registered.Status);
        Assert.Equal([StepNature.Registration, StepNature.Call], registered.Steps.Select(step => step.Nature));
        Assert.Equal("NoPathInAnalyzedScope", PathFinder.Find(snapshot, new("Rel.App.OrderForm.GetNotifier()", "Rel.App.OrderForm.Notify()")).Status);
        Assert.Equal("NoPathInAnalyzedScope", PathFinder.Find(snapshot, new("Rel.App.OrderForm.OrderForm()", "Rel.App.OrderForm.Notify()", TraversalMode.Hierarchy)).Status);

        var callers = Relations(snapshot, "Rel.App.OrderForm.Notify()", TraversalDirection.Backward).Steps.Select(step => step.FromKey).ToArray();
        Assert.Contains(callers, key => key.Contains("OnSaved"));
        Assert.Contains(callers, key => key.Contains("RunLater"));
        Assert.DoesNotContain(callers, key => key.Contains("GetNotifier"));
        var references = Relations(snapshot, "Rel.App.OrderForm.Notify()", TraversalDirection.Backward, TraversalMode.AllReferences).Steps;
        Assert.Contains(references, step => step.FromKey.Contains("GetNotifier") && step.Nature == StepNature.Registration);
    }

    [Fact]
    public void UnboundCall_UniqueSyntaxCandidate_IsNeverStatic()
    {
        using var snapshot = Workspace.Open();
        var step = Assert.Single(Relations(snapshot, "Rel.App.Broken.CallsUnknown()", TraversalDirection.Forward).Steps);
        Assert.Equal(RelationBinding.Unbound, step.Relation.Binding);
        Assert.Equal(StepNature.SyntaxFallback, step.Nature);
        Assert.False(step.IsStatic);
        Assert.Equal("SyntaxFallback", Assert.Single(step.Relation.Candidates).Source);

        var path = PathFinder.Find(snapshot, new("Rel.App.Broken.CallsUnknown()", "Rel.Core.Repository.UniqueTarget()"));
        Assert.Equal("CandidatePath", path.Status);
        var excluded = PathFinder.Find(snapshot, new("Rel.App.Broken.CallsUnknown()", "Rel.Core.Repository.UniqueTarget()", IncludeCandidates: false));
        Assert.Equal("NotFound", excluded.Status);
        Assert.Contains("Unresolved", excluded.StopReasons);
        // Reverse lookup lists the candidate caller, still marked as a candidate.
        var back = Assert.Single(Relations(snapshot, "Rel.Core.Repository.UniqueTarget()", TraversalDirection.Backward).Steps);
        Assert.Equal(StepNature.SyntaxFallback, back.Nature);
    }

    [Fact]
    public void Dispatch_AndHierarchy_AreCandidatesNotCalls()
    {
        using var snapshot = Workspace.Open();
        var path = PathFinder.Find(snapshot, new("Rel.App.OrderForm.ViaInterface(Rel.Core.IRepository)", "Rel.Core.Repository.Save(int)"));
        Assert.Equal("CandidatePath", path.Status);
        Assert.Equal(StepNature.Dispatch, path.Steps[^1].Nature);
        var staticOnly = PathFinder.Find(snapshot, new("Rel.App.OrderForm.ViaInterface(Rel.Core.IRepository)", "Rel.Core.Repository.Save(int)", IncludeCandidates: false));
        Assert.Equal("CandidatePath", staticOnly.Status); // dispatch is still a candidate hop, never StaticPath

        var hierarchy = Relations(snapshot, "Rel.Core.Repository.Save(int)", TraversalDirection.Backward, TraversalMode.Hierarchy).Steps;
        Assert.Contains(hierarchy, step => step.Relation.Kind == RelationKind.Overrides && step.FromKey.Contains("AuditRepository"));
        Assert.Contains(hierarchy, step => step.Relation.Kind == RelationKind.Overrides && step.FromKey.Contains("SpecialRepository"));
        var implemented = Relations(snapshot, "Rel.Core.Repository.Save(int)", TraversalDirection.Forward, TraversalMode.Hierarchy).Steps;
        Assert.Contains(implemented, step => step.Relation.Kind == RelationKind.Implements && step.ToKey == "Rel.Core|M:Rel.Core.IRepository.Save(System.Int32)");
        Assert.Contains(Relations(snapshot, "Rel.Core.Repository", TraversalDirection.Forward, TraversalMode.Hierarchy).Steps,
            step => step.Relation.Kind == RelationKind.ImplementsInterface);
    }

    [Fact]
    public void Cycle_Terminates()
    {
        using var snapshot = Workspace.Open();
        var path = PathFinder.Find(snapshot, new("Rel.App.OrderForm.Loop()", "Rel.Core.Repository.UniqueTarget()"));
        Assert.Equal("NoPathInAnalyzedScope", path.Status);
        Assert.True(path.Visited < 10, "visited " + path.Visited);
        Assert.Equal("StaticPath", PathFinder.Find(snapshot, new("Rel.App.OrderForm.Loop()", "Rel.Core.Repository.Pong(int)")).Status);
    }

    [Fact]
    public void FanOut_TargetPathIsFound_WhereForwardOnlySearchExhaustsBudget()
    {
        using var snapshot = Workspace.Open();
        var forward = PathFinder.Find(snapshot, new("Rel.App.FanOut.Start()", "Rel.Core.Repository.Save(int)", MaxVisited: 100, Strategy: PathStrategy.Forward));
        Assert.Equal("NotFound", forward.Status);
        Assert.Contains("LimitReached:MaxVisited", forward.StopReasons);
        Assert.True(forward.FrontierCount > 0);
        var both = PathFinder.Find(snapshot, new("Rel.App.FanOut.Start()", "Rel.Core.Repository.Save(int)", MaxVisited: 100));
        Assert.Equal("StaticPath", both.Status);
        Assert.Contains(both.Steps, step => step.ToKey.EndsWith("DeepA"));
        Assert.True(both.Visited <= 100);
    }

    [Fact]
    public void Rules_AreSeparateFromBindings_AndCarryEvidence()
    {
        using var snapshot = Workspace.Open();
        var save = Relations(snapshot, "Rel.Core.Repository.Save(int)", TraversalDirection.Forward).Steps;
        var rule = Assert.Single(save, step => step.Relation.Kind == RelationKind.RuleProcedureCall);
        Assert.Equal("sql:dbo.usp_saveorder", rule.ToKey);
        Assert.Equal(RelationProvenance.RuleProcedureWrapper, rule.Relation.Provenance);
        Assert.Equal(RelationBinding.NotApplicable, rule.Relation.Binding);
        Assert.Equal(StepNature.Rule, rule.Nature);
        Assert.Null(rule.Relation.UnresolvedReason);
        Assert.Contains("if (id > 0)", rule.Relation.Conditions);

        var defaultJob = Assert.Single(Relations(snapshot, "Rel.App.OrderForm.DefaultJob()", TraversalDirection.Forward).Steps,
            step => step.Relation.Kind == RelationKind.RuleProcedureCall);
        Assert.Equal("sql:dbo.usp_defaultjob", defaultJob.ToKey);
        Assert.Equal("SqlObjectNotIndexed", defaultJob.Relation.UnresolvedReason);
        Assert.Contains("default argument", defaultJob.Relation.Detail);

        var adapter = Relations(snapshot, "Rel.App.OrderForm.CustomerSave()", TraversalDirection.Forward).Steps
            .Where(step => step.Relation.Kind == RelationKind.RuleAdapterCommand).ToArray();
        Assert.Equal(2, adapter.Length);
        var insert = Assert.Single(adapter, step => step.ToKey == "sql:dbo.usp_insertcustomer");
        Assert.Null(insert.Relation.UnresolvedReason);
        Assert.Contains(insert.Relation.Conditions, condition => condition.Contains("RowState Added"));
        var adapterFile = Workspace.PathOf("Rel.Core/CustomerTableAdapter.cs");
        Assert.Equal(adapterFile, insert.Relation.RuleFile, ignoreCase: true);
        Assert.Contains("usp_InsertCustomer", File.ReadAllLines(adapterFile)[insert.Relation.RuleLine!.Value - 1]);
        Assert.Equal("SqlObjectNotIndexed", Assert.Single(adapter, step => step.ToKey == "sql:dbo.usp_updatecustomer").Relation.UnresolvedReason);
    }

    [Fact]
    public void NotFound_IsDistinguishedFromNoPath()
    {
        using var snapshot = Workspace.Open();
        var blocked = PathFinder.Find(snapshot, new("Rel.App.OrderForm.DefaultJob()", "sql:dbo.usp_saveorder"));
        Assert.Equal("NotFound", blocked.Status);
        Assert.Contains("NotIndexed", blocked.StopReasons);
        Assert.Equal("NoRelationsInAnalyzedScope", Relations(snapshot, "Rel.App.OrderForm.DefaultJob()", TraversalDirection.Backward).Status);
        Assert.Equal("TargetNotFound", PathFinder.Find(snapshot, new("Rel.App.OrderForm.DefaultJob()", "Rel.App.DoesNotExist()")).Status);
        Assert.Equal("ExternalSymbol", RelationQueries.GetRelations(snapshot,
            "System.Data.Common|M:System.Data.Common.DbDataAdapter.Update(System.Data.DataTable)", TraversalDirection.Forward, new()).Status);
    }

    [Fact]
    public void Excerpts_AreVerbatimIndexedSource_ForCSharpAndSql()
    {
        using var snapshot = Workspace.Open();
        var path = PathFinder.Find(snapshot, new("Rel.App.FanOut.Start()", "sql:dbo.usp_saveorder"));
        Assert.Equal("CandidatePath", path.Status);
        var excerpts = SourceExcerpts.Build(snapshot, path, 100_000);
        Assert.Equal("Complete", excerpts.Status);
        Assert.Equal(path.Generation, excerpts.Generation);
        Assert.False(excerpts.Stale);
        foreach (var step in path.Steps)
            Assert.Contains(excerpts.Items, item => item.Role == "CallSite" && item.StepIndex == step.Index);
        foreach (var item in excerpts.Items.Where(item => item.Language == "CSharp"))
        {
            var lines = File.ReadAllLines(item.File)[(item.StartLine - 1)..item.EndLine];
            Assert.Equal(string.Join("\n", lines), item.Text!.ReplaceLineEndings("\n"));
        }
        var sql = Assert.Single(excerpts.Items, item => item.Role == "SqlDefinition");
        Assert.Equal("Sql", sql.Language);
        Assert.StartsWith("CREATE PROCEDURE dbo.usp_SaveOrder", sql.Text);
        Assert.True(sql.DiskMatches);
        Assert.Contains("Saved = 1", sql.Text);
    }

    [Fact]
    public void Excerpts_OverBudget_AreSplitExplicitlyAndReadableInParts()
    {
        using var snapshot = Workspace.Open();
        var path = PathFinder.Find(snapshot, new("Rel.App.FanOut.Start()", "sql:dbo.usp_saveorder"));
        var full = SourceExcerpts.Build(snapshot, path, 100_000, includeContext: false);
        var tight = SourceExcerpts.Build(snapshot, path, 20, includeContext: false);
        Assert.Equal("RequiredEvidenceExceedsBudget", tight.Status);
        Assert.True(tight.UsedChars <= 20);
        Assert.False(tight.Items[0].Complete);
        Assert.NotEmpty(tight.Pending);
        // Every required piece is recoverable verbatim through bounded reads.
        foreach (var expected in full.Items)
        {
            var text = new System.Text.StringBuilder();
            int line = expected.StartLine, column = 1;
            for (int guard = 0; guard < 100; guard++)
            {
                var part = SourceExcerpts.Read(snapshot, expected.File, expected.ContentHash, line, expected.EndLine, 20, column);
                Assert.Equal(part.Complete ? "Complete" : "Partial", part.Status);
                text.Append(part.Text);
                if (part.Complete) break;
                line = part.NextStartLine!.Value; column = part.NextColumn!.Value;
            }
            Assert.Equal(expected.Text, text.ToString());
        }
        Assert.Equal("IndexedVersionChanged", SourceExcerpts.Read(snapshot, full.Items[0].File, "0000", 1, 1, 100).Status);
    }
}
