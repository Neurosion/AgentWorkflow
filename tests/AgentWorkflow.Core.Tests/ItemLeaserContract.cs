using Shouldly;
namespace AgentWorkflow.Core.Tests;

public sealed class ManualClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

// IItemLeaser contract (Contracts/Plan.cs): exclusive, expiring, opaque. Run on every store that offers it.
public abstract class ItemLeaserContract
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    protected static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    protected ManualClock Clock { get; } = new(T0);

    protected abstract IStateStore Create();

    protected abstract Task<ItemSnapshot> Seed(IStateStore store, ItemSnapshot item);

    protected static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    protected async Task<(IStateStore Store, IItemLeaser Leaser, ItemSnapshot Item)> Seeded()
    {
        var store = Create();
        var item = await Seed(store, new ItemSnapshot("a", "open", Dict(("k", 1L)), 0));
        return (store, (IItemLeaser)store, item);
    }

    [Fact]
    public async Task Acquire_free_item_returns_handle_expiring_after_ttl()
    {
        var (_, leaser, _) = await Seeded();

        var r = await leaser.Acquire("a", "me", Ttl, Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.ShouldBe(new LeaseHandle("a", "me", T0 + Ttl));
    }

    [Fact]
    public async Task Same_owner_renews()
    {
        var (_, leaser, _) = await Seeded();
        await leaser.Acquire("a", "me", Ttl, Ct);
        Clock.Now = T0.AddSeconds(10);

        var again = await leaser.Acquire("a", "me", Ttl, Ct);

        again.Value!.Until.ShouldBe(T0.AddSeconds(40));
        (await leaser.Acquire("a", "rival", Ttl, Ct)).Violation!.Code.ShouldBe("plan-contended");
    }

    [Fact]
    public async Task Another_owner_is_contended_while_unexpired()
    {
        var (_, leaser, _) = await Seeded();
        await leaser.Acquire("a", "me", Ttl, Ct);
        Clock.Now = T0.AddSeconds(29);

        var r = await leaser.Acquire("a", "rival", Ttl, Ct);

        r.Violation!.Code.ShouldBe("plan-contended");
        r.Violation.Message.ShouldContain("a");
    }

    [Fact]
    public async Task Expired_lease_is_taken_over_and_the_old_handle_no_longer_releases()
    {
        var (_, leaser, _) = await Seeded();
        var old = (await leaser.Acquire("a", "me", Ttl, Ct)).Value!;
        Clock.Now = T0.AddSeconds(31);

        var taken = await leaser.Acquire("a", "rival", Ttl, Ct);
        await leaser.Release(old, Ct);

        taken.IsOk.ShouldBeTrue(taken.Violation?.Message);
        (await leaser.Acquire("a", "me", Ttl, Ct)).Violation!.Code.ShouldBe("plan-contended"); // rival's lease survived the stale release
    }

    [Fact]
    public async Task Release_frees_the_item_and_is_idempotent()
    {
        var (_, leaser, _) = await Seeded();
        var handle = (await leaser.Acquire("a", "me", Ttl, Ct)).Value!;

        (await leaser.Release(handle, Ct)).IsOk.ShouldBeTrue();
        (await leaser.Release(handle, Ct)).IsOk.ShouldBeTrue();
        (await leaser.Release(new LeaseHandle("never-leased", "me", T0), Ct)).IsOk.ShouldBeTrue();

        (await leaser.Acquire("a", "rival", Ttl, Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task Concurrent_acquire_of_one_item_exactly_one_wins()
    {
        var (_, leaser, _) = await Seeded();

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(n => Task.Run(() => leaser.Acquire("a", $"owner{n}", Ttl, Ct), Ct)));

        results.Count(r => r.IsOk).ShouldBe(1);
        results.Where(r => !r.IsOk).ShouldAllBe(r => r.Violation!.Code == "plan-contended");
    }

    [Fact]
    public async Task Leases_on_different_items_are_independent()
    {
        var (store, leaser, _) = await Seeded();
        await Seed(store, new ItemSnapshot("b", "open", Dict(), 0));

        (await leaser.Acquire("a", "me", Ttl, Ct)).IsOk.ShouldBeTrue();
        (await leaser.Acquire("b", "rival", Ttl, Ct)).IsOk.ShouldBeTrue();
    }

    protected static string Shape(ItemSnapshot i) =>
        $"{i.Id}|{i.State}|{i.Token}|{string.Join(",", i.Fields.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => $"{f.Key}={f.Value}"))}";

    [Fact]
    public async Task Leases_are_invisible_to_get_find_and_the_token()
    {
        var (store, leaser, _) = await Seeded();
        await Seed(store, new ItemSnapshot("b", "open", Dict(("n", "x")), 0));
        var index = (IItemIndex)store;
        var getBefore = (await store.Get("a", Ct))!;
        var findBefore = await index.Find(new ItemFilter(), Ct);

        var handle = (await leaser.Acquire("a", "me", Ttl, Ct)).Value!;
        await leaser.Acquire("b", "me", Ttl, Ct);

        Shape((await store.Get("a", Ct))!).ShouldBe(Shape(getBefore));
        (await index.Find(new ItemFilter(), Ct)).Select(Shape).ShouldBe(findBefore.Select(Shape));
        // The lease owner and a plain writer both still use the unchanged token.
        (await store.Apply("a", getBefore.Token, [new SetField("k", 2L)], Ct)).IsOk.ShouldBeTrue();
        await leaser.Release(handle, Ct);
        (await store.Get("a", Ct))!.Fields.Keys.ShouldBe(["k"]);
    }

    [Fact]
    public async Task Leased_item_can_be_deleted()
    {
        var (store, leaser, item) = await Seeded();
        await leaser.Acquire("a", "me", Ttl, Ct);

        (await ((IItemDeleter)store).Delete("a", item.Token, Ct)).IsOk.ShouldBeTrue();

        (await store.Get("a", Ct)).ShouldBeNull();
        (await ((IItemIndex)store).Find(new ItemFilter(), Ct)).ShouldBeEmpty();
    }
}
