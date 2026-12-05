using System;
using System.Data;
using Rel.Core;

namespace Rel.App;

public class OrderForm
{
    public event EventHandler? Saved;
    private readonly Repository _repo = new();

    public OrderForm()
    {
        Saved += OnSaved;
    }

    public void btnSave_Click(object? sender, EventArgs e)
    {
        SaveOrder(5);
    }

    private void SaveOrder(int id)
    {
        _repo.Save(id);
        _repo.Save("A");
    }

    private void OnSaved(object? sender, EventArgs e) => Notify();

    private void Notify() { }

    public Action GetNotifier() => Notify;

    public void RunLater()
    {
        Action deferred = () => Notify();
        deferred();
    }

    public void CustomerSave()
    {
        new CustomerTableAdapter().Update(new DataTable());
    }

    public void DefaultJob()
    {
        Db.ExecuteDefault();
    }

    public void Loop() => _repo.Ping(3);

    public void Tick(short value) => _repo.Ping(value);

    public void ViaInterface(IRepository repository) => repository.Save(1);
}
