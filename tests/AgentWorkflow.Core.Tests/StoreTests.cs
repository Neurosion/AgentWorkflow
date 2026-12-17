using Shouldly;
namespace AgentWorkflow.Core.Tests;

public class StoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly IReadOnlyDictionary<string, object?> NoData = new Dictionary<string, object?>();

    private static InMemoryStateStore Seeded(long token = 0)
    {
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("a", "new", new Dictionary<string, object?> { ["k"] = 1 }, token));
        return store;
    }

    [Fact]
    public async Task Get_unknown_is_null() =>
        (await new InMemoryStateStore().Get("x", Ct)).ShouldBeNull();

    [Fact]
    public async Task Seed_then_get()
    {
        var item = await Seeded().Get("a", Ct);
        item!.State.ShouldBe("new");
        item.Token.ShouldBe(0);
    }

    [Fact]
    public async Task Apply_unknown_item()
    {
        var r = await new InMemoryStateStore().Apply("x", 0, [], Ct);
        r.Violation!.Code.ShouldBe("unknown-item");
    }

    [Fact]
    public async Task Apply_applies_ops_and_advances_token()
    {
        var store = Seeded(5);
        var r = await store.Apply("a", 5, [new SetState("done"), new SetField("n", 2), new EmitEvent("e", NoData)], Ct);
        r.IsOk.ShouldBeTrue();
        r.Value!.Token.ShouldBe(6);
        r.Value.State.ShouldBe("done");
        r.Value.Fields["n"].ShouldBe(2);
        r.Value.Fields["k"].ShouldBe(1);
        (await store.Get("a", Ct))!.ShouldBe(r.Value);
    }

    [Fact]
    public async Task Stale_token_changes_nothing()
    {
        var store = Seeded(1);
        var r = await store.Apply("a", 0, [new SetState("done")], Ct);
        r.Violation!.Code.ShouldBe("stale-token");
        var item = (await store.Get("a", Ct))!;
        item.State.ShouldBe("new");
        item.Token.ShouldBe(1);
    }

    [Fact]
    public async Task Emit_only_still_advances_token_without_change()
    {
        var store = Seeded();
        var r = await store.Apply("a", 0, [new EmitEvent("e", NoData)], Ct);
        r.Value!.State.ShouldBe("new");
        r.Value.Fields.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Concurrent_apply_same_token_one_wins()
    {
        var store = Seeded();
        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(i =>
            Task.Run(() => store.Apply("a", 0, [new SetField("w", i)], Ct))));
        results.Count(r => r.IsOk).ShouldBe(1);
        results.Count(r => r.Violation?.Code == "stale-token").ShouldBe(49);
        (await store.Get("a", Ct))!.Token.ShouldBe(1);
    }
}
