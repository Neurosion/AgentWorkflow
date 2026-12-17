using Shouldly;
namespace AgentWorkflow.Core.Tests;

public sealed class InMemoryStoreCapabilityTests : StoreCapabilityContract
{
    protected override IStateStore Create() => new InMemoryStateStore();

    protected override Task<ItemSnapshot> Seed(IStateStore store, ItemSnapshot item)
    {
        ((InMemoryStateStore)store).Seed(item);
        return Task.FromResult(item);
    }

    [Fact]
    public async Task Restore_advances_token_by_one()
    {
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("a", "s", new Dictionary<string, object?>(), 5));
        var r = await store.Restore(new ItemSnapshot("a", "t", new Dictionary<string, object?>(), 0), 5, Ct);
        r.Value!.Token.ShouldBe(6);
    }
}

public sealed class FileStoreCapabilityTests : StoreCapabilityContract, IDisposable
{
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var d in _dirs)
            if (Directory.Exists(d)) Directory.Delete(d, recursive: true);
    }

    protected override IStateStore Create()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ue-filecap-" + Guid.NewGuid().ToString("N"));
        _dirs.Add(dir);
        return new FileStateStore(dir);
    }

    protected override async Task<ItemSnapshot> Seed(IStateStore store, ItemSnapshot item)
    {
        var r = await ((FileStateStore)store).Seed(item, Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return r.Value!;
    }
}

public sealed class InMemoryIdCounterTests : IdCounterContract
{
    protected override IStateStore Create() => new InMemoryStateStore();
}

public sealed class FileIdCounterTests : IdCounterContract, IDisposable
{
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var d in _dirs)
            if (Directory.Exists(d)) Directory.Delete(d, recursive: true);
    }

    protected override IStateStore Create()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ue-idcounter-" + Guid.NewGuid().ToString("N"));
        _dirs.Add(dir);
        return new FileStateStore(dir);
    }

    [Fact]
    public async Task The_count_survives_a_new_store_over_the_same_folder()
    {
        var store = (FileStateStore)Create();
        await store.Next("US-", 0, Ct);
        await store.Next("US-", 0, Ct);
        var root = _dirs[^1];

        (await new FileStateStore(root).Next("US-", 0, Ct)).Value.ShouldBe(3);
    }

    [Fact]
    public async Task A_corrupt_counter_file_restarts_above_the_floor()
    {
        var store = (FileStateStore)Create();
        await store.Next("US-", 0, Ct);
        await File.WriteAllTextAsync(Path.Combine(_dirs[^1], ".counters", "US-.counter"), "garbage", Ct);

        (await store.Next("US-", 7, Ct)).Value.ShouldBe(8);
    }
}
