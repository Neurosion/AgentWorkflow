using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Behaviours every IStateStore must meet. Token is opaque here: it must change on each successful Apply, not advance by 1.
public abstract class StoreContract
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly IReadOnlyDictionary<string, object?> NoData = new Dictionary<string, object?>();

    protected abstract IStateStore Create();

    // Returns the stored snapshot (with the store's real token).
    protected abstract Task<ItemSnapshot> Seed(IStateStore store, ItemSnapshot item);

    protected async Task<(IStateStore Store, ItemSnapshot Item)> Seeded()
    {
        var store = Create();
        var item = await Seed(store, new ItemSnapshot("a", "new", new Dictionary<string, object?> { ["k"] = 1L }, 0));
        return (store, item);
    }

    [Fact]
    public async Task Get_unknown_is_null() =>
        (await Create().Get("nope", Ct)).ShouldBeNull();

    [Fact]
    public async Task Seed_then_get()
    {
        var (store, seeded) = await Seeded();
        var item = await store.Get("a", Ct);
        item!.State.ShouldBe("new");
        item.Fields["k"].ShouldBe(1L);
        item.Token.ShouldBe(seeded.Token);
    }

    [Fact]
    public async Task Apply_unknown_item()
    {
        var r = await Create().Apply("nope", 0, [], Ct);
        r.Violation!.Code.ShouldBe("unknown-item");
    }

    [Fact]
    public async Task Apply_applies_ops_ignores_events_and_changes_token()
    {
        var (store, seeded) = await Seeded();
        var r = await store.Apply("a", seeded.Token,
            [new SetState("done"), new SetField("n", 2L), new EmitEvent("e", NoData)], Ct);
        r.IsOk.ShouldBeTrue();
        r.Value!.State.ShouldBe("done");
        r.Value.Fields["n"].ShouldBe(2L);
        r.Value.Fields["k"].ShouldBe(1L);
        r.Value.Token.ShouldNotBe(seeded.Token);
        var reread = (await store.Get("a", Ct))!;
        reread.Token.ShouldBe(r.Value.Token);
        reread.State.ShouldBe("done");
    }

    [Fact]
    public async Task Stale_token_fails_and_changes_nothing()
    {
        var (store, seeded) = await Seeded();
        var first = await store.Apply("a", seeded.Token, [new SetState("one")], Ct);
        var stale = await store.Apply("a", seeded.Token, [new SetState("two")], Ct);

        stale.Violation!.Code.ShouldBe("stale-token");
        var now = await store.Get("a", Ct);
        now!.State.ShouldBe("one");
        now.Token.ShouldBe(first.Value!.Token);
    }

    [Fact]
    public async Task Fresh_token_chains()
    {
        var (store, seeded) = await Seeded();
        var one = await store.Apply("a", seeded.Token, [new SetField("n", 1L)], Ct);
        var two = await store.Apply("a", one.Value!.Token, [new SetField("n", 2L)], Ct);
        two.IsOk.ShouldBeTrue();
        two.Value!.Fields["n"].ShouldBe(2L);
    }

    [Fact]
    public async Task Concurrent_apply_same_token_exactly_one_wins()
    {
        var (store, seeded) = await Seeded();
        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(i => Task.Run(() => store.Apply("a", seeded.Token, [new SetField("who", (long)i)], Ct), Ct)));

        results.Count(r => r.IsOk).ShouldBe(1);
        results.Where(r => !r.IsOk).ShouldAllBe(r => r.Violation!.Code == "stale-token");
        var winner = results.Single(r => r.IsOk).Value!;
        (await store.Get("a", Ct))!.Fields["who"].ShouldBe(winner.Fields["who"]);
    }
}
