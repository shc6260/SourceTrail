using System.Data;
using System.Data.Common;

namespace Rel.Core;

/// <summary>Shape of a Designer-generated TableAdapter. Never connects to a database.</summary>
public class CustomerTableAdapter
{
    private FixtureDataAdapter? _adapter;

    private FixtureDataAdapter Adapter
    {
        get
        {
            if (_adapter is null) InitAdapter();
            return _adapter!;
        }
    }

    private void InitAdapter()
    {
        _adapter = new FixtureDataAdapter();
        _adapter.InsertCommand = new FixtureCommand();
        _adapter.InsertCommand.CommandText = "dbo.usp_InsertCustomer";
        _adapter.UpdateCommand = new FixtureCommand();
        _adapter.UpdateCommand.CommandText = "dbo.usp_UpdateCustomer";
    }

    public virtual int Update(DataTable table) => Adapter.Update(table);
}

public sealed class FixtureDataAdapter : DbDataAdapter { }

public sealed class FixtureCommand : DbCommand
{
#pragma warning disable CS8765
    public override string CommandText { get; set; } = "";
#pragma warning restore CS8765
    public override int CommandTimeout { get; set; }
    public override CommandType CommandType { get; set; }
    public override bool DesignTimeVisible { get; set; }
    public override UpdateRowSource UpdatedRowSource { get; set; }
    protected override DbConnection? DbConnection { get; set; }
    protected override DbParameterCollection DbParameterCollection => throw new System.NotSupportedException();
    protected override DbTransaction? DbTransaction { get; set; }
    public override void Cancel() { }
    public override int ExecuteNonQuery() => 0;
    public override object? ExecuteScalar() => null;
    public override void Prepare() { }
    protected override DbParameter CreateDbParameter() => throw new System.NotSupportedException();
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new System.NotSupportedException();
}
