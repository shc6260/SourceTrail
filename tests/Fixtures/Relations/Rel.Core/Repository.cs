namespace Rel.Core;

public interface IRepository
{
    void Save(int id);
}

public class Repository : IRepository
{
    public virtual void Save(int id)
    {
        if (id > 0)
            Db.ExecuteProcedure(Procs.Save, id);
        Log("saved");
    }

    public void Save(string code) => Log(code);

    protected void Log(string message) { }

    public void Ping(int n)
    {
        if (n > 0) Pong(n - 1);
    }

    public void Pong(int n) => Ping(n);

    public void UniqueTarget() { }
}

public class AuditRepository : Repository
{
    public override void Save(int id)
    {
        base.Save(id);
    }
}

public static class RepositoryExtensions
{
    public static void SaveAll(this IRepository repository, int[] ids)
    {
        foreach (var id in ids) repository.Save(id);
    }
}
