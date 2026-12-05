namespace Rel.Core;

/// <summary>Configured DB wrapper. Never connects to a database.</summary>
public static class Db
{
    public static int ExecuteProcedure(string name, object? args = null) => 0;
    public static int ExecuteDefault(string name = "dbo.usp_DefaultJob") => 0;
}

public static class Procs
{
    public const string Save = "dbo.usp_SaveOrder";
}
