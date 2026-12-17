using Shouldly;
namespace AgentWorkflow.Core.Tests;

public sealed class InMemoryIndexTests : IndexContract
{
    protected override IItemIndex Create() => new InMemoryStateStore();

    protected override Task Seed(IItemIndex index, string id, string state, Dictionary<string, object?> fields)
    {
        ((InMemoryStateStore)index).Seed(new ItemSnapshot(id, state, fields, 0));
        return Task.CompletedTask;
    }
}

public sealed class FileIndexTests : IndexContract, IDisposable
{
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var d in _dirs)
            if (Directory.Exists(d)) Directory.Delete(d, recursive: true);
    }

    private string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ue-index-" + Guid.NewGuid().ToString("N"));
        _dirs.Add(dir);
        return dir;
    }

    protected override IItemIndex Create() => new FileStateStore(NewDir());

    protected override async Task Seed(IItemIndex index, string id, string state, Dictionary<string, object?> fields) =>
        (await ((FileStateStore)index).Seed(new ItemSnapshot(id, state, fields, 0), Ct)).IsOk.ShouldBeTrue();

    [Fact]
    public async Task Corrupt_item_is_skipped_by_find_but_reported_by_get()
    {
        var dir = NewDir();
        var store = new FileStateStore(dir);
        await Seed(store, "good", "open", new Dictionary<string, object?>());
        await File.WriteAllTextAsync(Path.Combine(dir, "bad.json"), "{ not json", Ct);

        (await store.Find(new ItemFilter(), Ct)).Select(i => i.Id).ShouldBe(["good"]);
        (await store.Read("bad", Ct)).Violation!.Code.ShouldBe("corrupt-item");
    }
}
