using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Optional store capabilities (IItemDeleter, IItemRestorer) every store that offers them must meet.
public abstract class StoreCapabilityContract
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract IStateStore Create();

    protected abstract Task<ItemSnapshot> Seed(IStateStore store, ItemSnapshot item);

    private async Task<(IStateStore Store, IItemDeleter Del, IItemRestorer Res, ItemSnapshot Item)> Seeded()
    {
        var store = Create();
        var item = await Seed(store, new ItemSnapshot("a", "new", new Dictionary<string, object?> { ["k"] = 1L, ["gone"] = "x" }, 0));
        return (store, (IItemDeleter)store, (IItemRestorer)store, item);
    }

    [Fact]
    public async Task Delete_removes_item()
    {
        var (store, del, _, item) = await Seeded();
        (await del.Delete("a", item.Token, Ct)).IsOk.ShouldBeTrue();
        (await store.Get("a", Ct)).ShouldBeNull();
        (await ((IItemIndex)store).Find(new ItemFilter(), Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Delete_stale_token_changes_nothing()
    {
        var (store, del, _, item) = await Seeded();
        var r = await del.Delete("a", item.Token + 12345, Ct);
        r.Violation!.Code.ShouldBe("stale-token");
        (await store.Get("a", Ct))!.Token.ShouldBe(item.Token);
    }

    [Fact]
    public async Task Delete_unknown_item() =>
        (await ((IItemDeleter)Create()).Delete("nope", 0, Ct)).Violation!.Code.ShouldBe("unknown-item");

    [Fact]
    public async Task Concurrent_delete_same_token_exactly_one_wins()
    {
        var (_, del, _, item) = await Seeded();
        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => del.Delete("a", item.Token, Ct), Ct)));
        results.Count(r => r.IsOk).ShouldBe(1);
        results.Where(r => !r.IsOk).ShouldAllBe(r => r.Violation!.Code == "unknown-item" || r.Violation!.Code == "stale-token");
    }

    [Fact]
    public async Task Restore_makes_state_and_fields_exactly_the_image()
    {
        var (store, _, res, item) = await Seeded();
        var image = new ItemSnapshot("a", "done", new Dictionary<string, object?> { ["k"] = 7L, ["new"] = "y" }, 999);
        var r = await res.Restore(image, item.Token, Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.State.ShouldBe("done");
        r.Value.Fields.Keys.OrderBy(k => k).ShouldBe(["k", "new"]);
        r.Value.Fields["k"].ShouldBe(7L);
        r.Value.Token.ShouldNotBe(item.Token);
        r.Value.Token.ShouldNotBe(999);
        var reread = (await store.Get("a", Ct))!;
        reread.State.ShouldBe("done");
        reread.Fields.ContainsKey("gone").ShouldBeFalse();
        reread.Token.ShouldBe(r.Value.Token);
    }

    [Fact]
    public async Task Restore_stale_token_changes_nothing()
    {
        var (store, _, res, item) = await Seeded();
        var r = await res.Restore(new ItemSnapshot("a", "done", new Dictionary<string, object?>(), 0), item.Token + 12345, Ct);
        r.Violation!.Code.ShouldBe("stale-token");
        var now = (await store.Get("a", Ct))!;
        now.State.ShouldBe("new");
        now.Fields.ContainsKey("gone").ShouldBeTrue();
    }

    [Fact]
    public async Task Restore_unknown_item()
    {
        var r = await ((IItemRestorer)Create()).Restore(new ItemSnapshot("nope", "s", new Dictionary<string, object?>(), 0), 0, Ct);
        r.Violation!.Code.ShouldBe("unknown-item");
    }

    [Fact]
    public async Task Restored_item_accepts_apply_with_returned_token()
    {
        var (store, _, res, item) = await Seeded();
        var r = await res.Restore(new ItemSnapshot("a", "x", new Dictionary<string, object?>(), 0), item.Token, Ct);
        (await store.Apply("a", r.Value!.Token, [new SetState("y")], Ct)).IsOk.ShouldBeTrue();
    }
}
