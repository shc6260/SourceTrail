using SourceTrail.Relations;
using Xunit;

namespace SourceTrail.Tests;

/// <summary>Regressions found in review: accessor execution nodes, parameter names in API shape, rule settings fingerprint.</summary>
[Collection("Relations")]
public sealed class RelationRegressionTests
{
    private const string AccessorsSource = """
        namespace Rel.Core;

        public class Accessors
        {
            private int _value;

            public int Value
            {
                get { return 1; }
                set { _value = value; WriteTarget(); }
            }

            public int Computed => ReadTarget();

            public int Auto { get; set; }

            public void WriteTarget() { }

            public int ReadTarget() => _value;

            public int Read() => Value;

            public void Write() { Value = 2; }

            public void Compound() { Value += 1; }

            public void Increment() { Value++; }

            public void Deconstruct() { (Value, Auto) = (3, 4); }

            public void Initialize() { var created = new Accessors { Value = 5 }; }

            public int ReadComputed() => Computed;

            public int ReadAuto() => Auto;
        }
        """;

    private static string Status(RelationTestWorkspace workspace, string start, string target)
    {
        using var snapshot = workspace.Open();
        return PathFinder.Find(snapshot, new PathRequest(start, target)).Status;
    }

    private static string[] ForwardKeys(RelationTestWorkspace workspace, string symbol, TraversalMode mode = TraversalMode.Calls)
    {
        using var snapshot = workspace.Open();
        var result = RelationQueries.GetRelations(snapshot, symbol, TraversalDirection.Forward, new TraversalOptions(mode));
        Assert.True(result.Symbol is not null, symbol + ": " + result.Status);
        return result.Steps.Select(step => step.ToKey).ToArray();
    }

    [Fact]
    public async Task PropertyAccessors_AreSeparateNodes_LinkedByReadOrWriteContext()
    {
        using var workspace = RelationTestWorkspace.Create();
        workspace.Write("Rel.Core/Accessors.cs", AccessorsSource);
        workspace.Write("Rel.App/AccessorUser.cs", "namespace Rel.App;\n\npublic static class AccessorUser\n{\n    public static int Use(Rel.Core.Accessors a) => a.Auto;\n}\n");
        await workspace.RefreshAsync();

        const string get = "Rel.Core|M:Rel.Core.Accessors.get_Value", set = "Rel.Core|M:Rel.Core.Accessors.set_Value(System.Int32)";
        const string writeTarget = "Rel.Core.Accessors.WriteTarget()";
        // Reading runs only the getter; the setter's call is not on the read path.
        Assert.Equal([get], ForwardKeys(workspace, "Rel.Core.Accessors.Read()"));
        Assert.Equal("NoPathInAnalyzedScope", Status(workspace, "Rel.Core.Accessors.Read()", writeTarget));
        // Writes (assignment, object initializer, deconstruction) run the setter; compound and ++ run both.
        Assert.Equal([set], ForwardKeys(workspace, "Rel.Core.Accessors.Write()"));
        Assert.Equal([get, set], ForwardKeys(workspace, "Rel.Core.Accessors.Compound()").Order(StringComparer.Ordinal));
        Assert.Equal([get, set], ForwardKeys(workspace, "Rel.Core.Accessors.Increment()").Order(StringComparer.Ordinal));
        foreach (var writer in new[] { "Write()", "Compound()", "Increment()", "Deconstruct()", "Initialize()" })
            Assert.Equal("StaticPath", Status(workspace, "Rel.Core.Accessors." + writer, writeTarget));
        Assert.DoesNotContain(get, ForwardKeys(workspace, "Rel.Core.Accessors.Deconstruct()"));
        // Expression-bodied property: the arrow body is the getter.
        Assert.Equal("StaticPath", Status(workspace, "Rel.Core.Accessors.ReadComputed()", "Rel.Core.Accessors.ReadTarget()"));
        // Auto accessors run no source code: a reference, never a call.
        Assert.Empty(ForwardKeys(workspace, "Rel.Core.Accessors.ReadAuto()"));
        Assert.Equal(["Rel.Core|P:Rel.Core.Accessors.Auto"], ForwardKeys(workspace, "Rel.Core.Accessors.ReadAuto()", TraversalMode.AllReferences));

        // Giving only the getter a body changes the property's shape, so a reader in another file is reanalyzed.
        workspace.Replace("Rel.Core/Accessors.cs", "public int Auto { get; set; }", "public int Auto { get => ReadTarget(); set { } }");
        var result = await workspace.RefreshAsync();
        Assert.Contains(result.Reanalyzed, r => r.Path.Equals(workspace.PathOf("Rel.App/AccessorUser.cs"), StringComparison.OrdinalIgnoreCase));
        Assert.Equal("StaticPath", Status(workspace, "Rel.App.AccessorUser.Use(Rel.Core.Accessors)", "Rel.Core.Accessors.ReadTarget()"));
        await workspace.AssertEquivalentToFullRebuildAsync();
    }

    [Fact]
    public async Task ParameterRename_ReanalyzesNamedArgumentCaller()
    {
        using var workspace = RelationTestWorkspace.Create();
        workspace.Write("Rel.Core/Named.cs", "namespace Rel.Core;\n\npublic static class Named\n{\n    public static void Run(int oldName) { }\n}\n");
        workspace.Write("Rel.App/NamedCaller.cs", "namespace Rel.App;\n\npublic static class NamedCaller\n{\n    public static void Call() => Rel.Core.Named.Run(oldName: 1);\n}\n");
        await workspace.RefreshAsync();
        Assert.Equal(["Rel.Core|M:Rel.Core.Named.Run(System.Int32)"], ForwardKeys(workspace, "Rel.App.NamedCaller.Call()"));

        workspace.Replace("Rel.Core/Named.cs", "int oldName", "int newName");
        var result = await workspace.RefreshAsync();
        Assert.Contains(result.Reanalyzed, r => r.Path.Equals(workspace.PathOf("Rel.App/NamedCaller.cs"), StringComparison.OrdinalIgnoreCase));
        using (var snapshot = workspace.Open())
        {
            var relations = RelationQueries.GetRelations(snapshot, "Rel.App.NamedCaller.Call()", TraversalDirection.Forward,
                new TraversalOptions(TraversalMode.AllReferences));
            Assert.DoesNotContain(relations.Steps, step => step.Relation.Binding == RelationBinding.Bound && step.IsStatic);
        }
        Assert.NotEqual("StaticPath", Status(workspace, "Rel.App.NamedCaller.Call()", "Rel.Core.Named.Run(int)"));
        await workspace.AssertEquivalentToFullRebuildAsync();
    }

    [Fact]
    public async Task WrapperRuleChange_RebuildsAndMatchesFullIndexWithSameSettings()
    {
        using var workspace = RelationTestWorkspace.Create();
        Task<RefreshResult> Refresh(string database, params ProcedureWrapperRule[] wrappers) => RelationIndexer.RefreshAsync(new RelationIndexOptions
        {
            SolutionPath = workspace.Solution, DatabasePath = database, SqlFolder = workspace.Sql, ProcedureWrappers = wrappers
        }, CancellationToken.None);
        int WrapperRelations(string database) => RelationDump.Lines(database).Count(line => line.Contains("|" + RelationProvenance.RuleProcedureWrapper + "|"));
        async Task AssertMatchesFresh(params ProcedureWrapperRule[] wrappers)
        {
            var fresh = workspace.PathOf("fresh-" + Guid.NewGuid().ToString("N") + ".db");
            Assert.Equal("Full", (await Refresh(fresh, wrappers)).Kind);
            Assert.True(RelationDump.Lines(fresh).SetEquals(RelationDump.Lines(workspace.Database)), "Index differs from a full rebuild with the same settings.");
        }

        var wrappers = RelationTestWorkspace.Wrappers;
        await Refresh(workspace.Database, wrappers);
        int initial = WrapperRelations(workspace.Database);
        Assert.True(initial > 0);

        // Removing all rules without touching sources must not report NoChanges or keep the old rule relations.
        var removed = await Refresh(workspace.Database);
        Assert.Equal("Published", removed.Outcome);
        Assert.Equal("Full", removed.Kind);
        Assert.All(removed.Reanalyzed, r => Assert.Equal("FullBuild:AnalysisSettingsChanged", r.Reason));
        Assert.Equal(0, WrapperRelations(workspace.Database));
        await AssertMatchesFresh();
        Assert.Equal("NoChanges", (await Refresh(workspace.Database)).Outcome);

        // Changing a rule (only one wrapper) and adding the rest back are both applied.
        await Refresh(workspace.Database, wrappers[0]);
        int partial = WrapperRelations(workspace.Database);
        Assert.InRange(partial, 1, initial - 1);
        await AssertMatchesFresh(wrappers[0]);
        await Refresh(workspace.Database, wrappers);
        Assert.Equal(initial, WrapperRelations(workspace.Database));
        await AssertMatchesFresh(wrappers);

        // The same rules in another order are the same settings.
        Assert.Equal("NoChanges", (await Refresh(workspace.Database, [.. wrappers.Reverse()])).Outcome);
    }
}
