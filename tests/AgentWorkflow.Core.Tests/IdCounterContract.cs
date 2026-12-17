using Shouldly;
namespace AgentWorkflow.Core.Tests;

// IIdCounter contract (Contracts/Plan.cs): never twice, floor-aware, per key, invisible to Find. Run on every store that offers it.
public abstract class IdCounterContract
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract IStateStore Create();

    private static IIdCounter Counter(IStateStore store) => (IIdCounter)store;

    [Fact]
    public async Task Numbers_count_up_from_one()
    {
        var counter = Counter(Create());

        (await counter.Next("US-", 0, Ct)).Value.ShouldBe(1);
        (await counter.Next("US-", 0, Ct)).Value.ShouldBe(2);
        (await counter.Next("US-", 0, Ct)).Value.ShouldBe(3);
    }

    [Fact]
    public async Task A_floor_above_the_counter_moves_it_and_a_lower_one_does_not()
    {
        var counter = Counter(Create());
        await counter.Next("US-", 0, Ct);

        (await counter.Next("US-", 10, Ct)).Value.ShouldBe(11);
        (await counter.Next("US-", 3, Ct)).Value.ShouldBe(12);
    }

    [Fact]
    public async Task Keys_count_apart()
    {
        var counter = Counter(Create());
        await counter.Next("US-", 0, Ct);
        await counter.Next("US-", 0, Ct);

        (await counter.Next("BUG-", 0, Ct)).Value.ShouldBe(1);
        (await counter.Next("US-", 0, Ct)).Value.ShouldBe(3);
    }

    [Fact]
    public async Task Concurrent_callers_never_get_the_same_number()
    {
        var counter = Counter(Create());

        var all = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => counter.Next("US-", 0, Ct), Ct)));

        all.ShouldAllBe(r => r.IsOk);
        all.Select(r => r.Value).Order().ShouldBe(Enumerable.Range(1, 20).Select(i => (long)i));
    }

    [Fact]
    public async Task An_unsafe_key_is_refused()
    {
        var counter = Counter(Create());

        (await counter.Next("../x", 0, Ct)).Violation!.Code.ShouldBe("invalid-item-id");
        (await counter.Next("", 0, Ct)).Violation!.Code.ShouldBe("invalid-item-id");
    }

    [Fact]
    public async Task Releasing_the_last_number_hands_it_out_again()
    {
        var counter = Counter(Create());
        await counter.Next("US-", 0, Ct);
        await counter.Next("US-", 0, Ct);

        (await counter.Release("US-", 2, Ct)).Value.ShouldBeTrue();
        (await counter.Next("US-", 0, Ct)).Value.ShouldBe(2);
    }

    [Fact]
    public async Task A_number_another_create_moved_past_stays_spent()
    {
        var counter = Counter(Create());
        await counter.Next("US-", 0, Ct);
        await counter.Next("US-", 0, Ct);

        (await counter.Release("US-", 1, Ct)).Value.ShouldBeFalse();
        (await counter.Release("BUG-", 1, Ct)).Value.ShouldBeFalse();
        (await counter.Next("US-", 0, Ct)).Value.ShouldBe(3);
        (await counter.Release("../x", 1, Ct)).Violation!.Code.ShouldBe("invalid-item-id");
    }

    [Fact]
    public async Task Counters_are_not_items()
    {
        var store = Create();
        await Counter(store).Next("US-", 0, Ct);

        (await ((IItemIndex)store).Find(new ItemFilter(), Ct)).ShouldBeEmpty();
        (await store.Get("US-", Ct)).ShouldBeNull();
    }
}
