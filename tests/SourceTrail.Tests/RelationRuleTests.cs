using SourceTrail.Relations;
using Xunit;

namespace SourceTrail.Tests;

/// <summary>Project rules: WCF contract matching, wrapper parameters by name, local procedure names, inline SQL, delegate creation.</summary>
[Collection("Relations")]
public sealed class RelationRuleTests
{
    // Stand-ins for System.ServiceModel (not part of net10.0). The rule matches the attribute and base type names only.
    private const string ServiceModelStub = """
        namespace System.ServiceModel
        {
            [System.AttributeUsage(System.AttributeTargets.Interface | System.AttributeTargets.Class)]
            public sealed class ServiceContractAttribute : System.Attribute
            {
                public string? ConfigurationName { get; set; }
                public string? Name { get; set; }
                public string? Namespace { get; set; }
            }

            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class OperationContractAttribute : System.Attribute
            {
                public string? Action { get; set; }
                public string? ReplyAction { get; set; }
                public string? Name { get; set; }
                public bool AsyncPattern { get; set; }
            }

            public abstract class ClientBase<TChannel> where TChannel : class
            {
                protected TChannel Channel => null!;
            }
        }
        """;

    private const string Server = """
        using System.ServiceModel;

        namespace Rel.Core;

        [ServiceContract]
        public interface IOrderService
        {
            [OperationContract]
            int Save(string id);

            [OperationContract(Name = "Remove")]
            int Delete(string id);
        }

        public class OrderService : IOrderService
        {
            public int Save(string id)
            {
                string cmdText = "dbo.usp_SaveOrder";
                return CommandDb.ExecuteText(cmdText);
            }

            public int Delete(string id) => 0;
        }
        """;

    private const string Proxy = """
        using System.ServiceModel;

        namespace Rel.App.Proxy;

        [System.CodeDom.Compiler.GeneratedCode("System.ServiceModel", "4.0.0.0")]
        [ServiceContract(ConfigurationName = "Proxy.IOrderService")]
        public interface IOrderService
        {
            [OperationContract(Action = "http://tempuri.org/IOrderService/Save", ReplyAction = "http://tempuri.org/IOrderService/SaveResponse")]
            SaveResponse Save(SaveRequest request);

            [OperationContract(AsyncPattern = true, Action = "http://tempuri.org/IOrderService/Save", ReplyAction = "http://tempuri.org/IOrderService/SaveResponse")]
            System.IAsyncResult BeginSave(SaveRequest request, System.AsyncCallback? callback, object? state);

            SaveResponse EndSave(System.IAsyncResult result);

            [OperationContract(Action = "http://tempuri.org/IOrderService/Remove", ReplyAction = "http://tempuri.org/IOrderService/RemoveResponse")]
            int Delete(string id);
        }

        public class SaveRequest { public string? Id; }

        public class SaveResponse { public int Result; }

        public class OrderServiceClient : ClientBase<IOrderService>, IOrderService
        {
            SaveResponse IOrderService.Save(SaveRequest request) => Channel.Save(request);

            System.IAsyncResult IOrderService.BeginSave(SaveRequest request, System.AsyncCallback? callback, object? state) =>
                Channel.BeginSave(request, callback, state);

            SaveResponse IOrderService.EndSave(System.IAsyncResult result) => Channel.EndSave(result);

            public int Save(string id) => ((IOrderService)this).Save(new SaveRequest { Id = id }).Result;

            public void SaveAsync(string id) { }

            public int Delete(string id) => Channel.Delete(id);
        }

        public class OrderScreen
        {
            public int Click() => new OrderServiceClient().Save("1");

            public void ClickAsync() => new OrderServiceClient().SaveAsync("1");

            public int Remove() => new OrderServiceClient().Delete("1");
        }
        """;

    private const string CommandDb = """
        namespace Rel.Core;

        public static class CommandDb
        {
            public static int ExecuteText(string cmdText) => 0;

            public static int ExecuteUpdate(object table, string? cmdDeleteText, string? cmdUpdateText, string? cmdInsertText) => 0;

            public static int ExecuteUpdate(string connection, object table, string? cmdInsertText, string? cmdUpdateText, string? cmdDeleteText) => 0;
        }
        """;

    private const string RuleUser = """
        using Rel.Core;

        namespace Rel.App;

        public static class RuleUser
        {
            public static void Updates(object table)
            {
                string cmdText = "dbo.usp_SaveOrder";
                CommandDb.ExecuteUpdate(table, null, null, cmdText);
                CommandDb.ExecuteUpdate("connection", table, null, "dbo.usp_UpdateCustomer", null);
            }

            public static void Reassigned(bool flag)
            {
                string cmd = "dbo.usp_SaveOrder";
                if (flag) cmd = "dbo.usp_Other";
                CommandDb.ExecuteText(cmd);
            }

            public static void Inline()
            {
                CommandDb.ExecuteText("SELECT *   FROM dbo.Orders\r\n WHERE Id = 1");
                CommandDb.ExecuteText("EXEC dbo.usp_SaveOrder @Id = 1");
            }

            public static void Delegates()
            {
                System.Action action = new System.Action(Inline);
                System.EventHandler handler = new System.EventHandler(OnEvent);
            }

            private static void OnEvent(object? sender, System.EventArgs e) { }

            public static int External()
            {
                var text = string.Empty;
                System.Console.Out.Flush();
                return text.Length;
            }
        }
        """;

    private static readonly ProcedureWrapperRule[] Rules =
    [
        .. RelationTestWorkspace.Wrappers,
        new("Rel.Core.CommandDb", "ExecuteText", 0),
        new("Rel.Core.CommandDb", "ExecuteUpdate", 0, "cmdInsertText"),
        new("Rel.Core.CommandDb", "ExecuteUpdate", 0, "cmdUpdateText"),
        new("Rel.Core.CommandDb", "ExecuteUpdate", 0, "cmdDeleteText"),
    ];

    private static async Task<RelationTestWorkspace> CreateAsync()
    {
        var workspace = RelationTestWorkspace.Create();
        workspace.Write("Rel.Core/ServiceModelStub.cs", ServiceModelStub);
        workspace.Write("Rel.Core/OrderService.cs", Server);
        workspace.Write("Rel.Core/CommandDb.cs", CommandDb);
        workspace.Write("Rel.App/OrderServiceProxy.cs", Proxy);
        workspace.Write("Rel.App/RuleUser.cs", RuleUser);
        var result = await RelationIndexer.RefreshAsync(new RelationIndexOptions
        {
            SolutionPath = workspace.Solution, DatabasePath = workspace.Database, SqlFolder = workspace.Sql, ProcedureWrappers = Rules
        }, CancellationToken.None);
        Assert.Equal("Published", result.Outcome);
        return workspace;
    }

    private static RelationsResult Forward(RelationSnapshot snapshot, string symbol, TraversalMode mode = TraversalMode.Calls)
    {
        var result = RelationQueries.GetRelations(snapshot, symbol, TraversalDirection.Forward, new TraversalOptions(mode));
        Assert.True(result.Symbol is not null, symbol + ": " + result.Status);
        return result;
    }

    private static IEnumerable<RelationRecord> Rule(RelationsResult result, string kind) =>
        result.Steps.Select(step => step.Relation).Concat(result.Unresolved).Where(relation => relation.Kind == kind).DistinctBy(r => r.Id);

    [Fact]
    public async Task WcfClientCall_ReachesServerImplementationThroughSoapAction()
    {
        using var workspace = await CreateAsync();
        using var snapshot = workspace.Open();
        const string save = "wcf:http://tempuri.org/IOrderService/Save";

        // Client wrapper call (ClientBase<T>): matched by operation name; Save and BeginSave share one Action.
        var call = Assert.Single(Rule(Forward(snapshot, "Rel.App.Proxy.OrderScreen.Click()"), RelationKind.RuleServiceCall));
        Assert.Equal(save, call.ToKey);
        Assert.Equal(RelationProvenance.RuleWcfContract, call.Provenance);
        Assert.Equal(RelationExecution.RuleCall, call.Execution);
        // Event-based XAsync wrapper and OperationContract.Name both resolve.
        Assert.Equal(save, Assert.Single(Rule(Forward(snapshot, "Rel.App.Proxy.OrderScreen.ClickAsync()"), RelationKind.RuleServiceCall)).ToKey);
        Assert.Equal("wcf:http://tempuri.org/IOrderService/Remove",
            Assert.Single(Rule(Forward(snapshot, "Rel.App.Proxy.OrderScreen.Remove()"), RelationKind.RuleServiceCall)).ToKey);

        // The generated proxy contract declares no service node; only the server contract does.
        var operation = Forward(snapshot, save);
        Assert.Equal("WcfOperation", operation.Symbol!.Kind);
        var receive = Assert.Single(Rule(operation, RelationKind.RuleServiceOperation));
        Assert.Equal("Rel.Core|M:Rel.Core.IOrderService.Save(System.String)", receive.ToKey);
        Assert.Contains(operation.Steps, step => step.Nature == StepNature.Rule && step.ToKey == receive.ToKey);

        // Full chain: screen → wcf → server contract → (dispatch) implementation → procedure via a local cmdText.
        var path = PathFinder.Find(snapshot, new PathRequest("Rel.App.Proxy.OrderScreen.Click()", "sql:dbo.usp_saveorder"));
        Assert.Equal("CandidatePath", path.Status);
        Assert.Contains(path.Steps, step => step.Relation.Kind == RelationKind.RuleServiceCall);
        Assert.Contains(path.Steps, step => step.ToKey == "Rel.Core|M:Rel.Core.OrderService.Save(System.String)");
        snapshot.Dispose();

        // Editing only the server implementation re-analyzes it; the result equals a full rebuild.
        workspace.Replace("Rel.Core/OrderService.cs", "string cmdText = \"dbo.usp_SaveOrder\";", "string cmdText = \"dbo.usp_InsertCustomer\";");
        var refresh = await RelationIndexer.RefreshAsync(new RelationIndexOptions
        {
            SolutionPath = workspace.Solution, DatabasePath = workspace.Database, SqlFolder = workspace.Sql, ProcedureWrappers = Rules
        }, CancellationToken.None);
        Assert.Equal("Incremental", refresh.Kind);
        await workspace.AssertEquivalentToFullRebuildAsync(Rules);
    }

    [Fact]
    public async Task WrapperRules_ParameterNameLocalNullAndInlineSql()
    {
        using var workspace = await CreateAsync();
        using var snapshot = workspace.Open();

        // By parameter name across overloads with different positions; null arguments send nothing.
        var updates = Rule(Forward(snapshot, "Rel.App.RuleUser.Updates(object)"), RelationKind.RuleProcedureCall).ToArray();
        Assert.Equal(2, updates.Length);
        var insert = Assert.Single(updates, r => r.ToKey == "sql:dbo.usp_saveorder");
        Assert.Null(insert.UnresolvedReason);
        Assert.Contains("local cmdText", insert.Detail);
        Assert.Contains(insert.Conditions, c => c.Contains("RowState Added"));
        var update = Assert.Single(updates, r => r.ToKey == "sql:dbo.usp_updatecustomer");
        Assert.Contains(update.Conditions, c => c.Contains("RowState Modified"));

        // A local assigned twice is not a constant.
        Assert.Equal("NonConstantProcedureName",
            Assert.Single(Rule(Forward(snapshot, "Rel.App.RuleUser.Reassigned(bool)"), RelationKind.RuleProcedureCall)).UnresolvedReason);

        // Inline SQL is not a missing procedure; EXEC text still names one.
        var inline = Rule(Forward(snapshot, "Rel.App.RuleUser.Inline()"), RelationKind.RuleProcedureCall).ToArray();
        var text = Assert.Single(inline, r => r.UnresolvedReason == "InlineSql");
        Assert.Null(text.ToKey);
        Assert.Equal("SELECT * FROM dbo.Orders WHERE Id = 1", text.TargetName);
        var exec = Assert.Single(inline, r => r.ToKey == "sql:dbo.usp_saveorder");
        Assert.Null(exec.UnresolvedReason);
        Assert.Contains("inline EXEC", exec.Detail);
    }

    [Fact]
    public async Task DelegateCreation_IsNotUnbound_AndExternalReferencesAreNotStored()
    {
        using var workspace = await CreateAsync();
        using var snapshot = workspace.Open();

        var delegates = Forward(snapshot, "Rel.App.RuleUser.Delegates()", TraversalMode.AllReferences);
        Assert.DoesNotContain(delegates.Steps.Select(s => s.Relation).Concat(delegates.Unresolved), r => r.Kind == RelationKind.Creates);
        Assert.Contains(delegates.Steps, s => s.Relation.Kind == RelationKind.MethodGroupReference && s.ToKey == "Rel.App|M:Rel.App.RuleUser.Inline");

        using var connection = RelationStore.Connect(workspace.Database, readOnly: true);
        var external = RelationStore.Scalar(connection, null,
            "SELECT count(*) FROM relation_v WHERE kind='References' AND to_key IS NOT NULL AND to_key NOT LIKE 'Rel.%'");
        Assert.Equal(0L, external);
        // Calls into metadata are still recorded (they are path ends, not references).
        Assert.Contains(Forward(snapshot, "Rel.App.RuleUser.External()").Steps, s => s.ToKey.StartsWith("System.", StringComparison.Ordinal));
    }
}
