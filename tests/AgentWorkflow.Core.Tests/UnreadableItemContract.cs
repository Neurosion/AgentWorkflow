using Shouldly;
namespace AgentWorkflow.Core.Tests;

// What every store does with an item that exists but cannot be decoded. A subclass supplies the store and how to corrupt an item.
public abstract class UnreadableItemContract
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract IStateStore CreateStore();

    protected abstract Task SeedGood(IStateStore store, string id, string state);

    protected abstract Task SeedCorrupt(IStateStore store, string id);

    private async Task<IStateStore> WithOneCorrupt()
    {
        var store = CreateStore();
        await SeedGood(store, "a", "open");
        await SeedGood(store, "b", "open");
        await SeedCorrupt(store, "bad");
        return store;
    }

    // R1
    [Fact]
    public async Task Fetch_of_a_corrupt_item_fails_corrupt_item_naming_it()
    {
        var store = await WithOneCorrupt();
        var fetched = await store.Fetch("bad", Ct);
        fetched.IsOk.ShouldBeFalse();
        fetched.Violation!.Code.ShouldBe("corrupt-item");
        fetched.Violation.Target.ShouldBe("bad");
        fetched.Violation.Message.ShouldNotBeNullOrWhiteSpace();
    }

    // R2
    [Fact]
    public async Task Fetch_and_Get_of_a_missing_item_give_null()
    {
        var store = await WithOneCorrupt();
        var fetched = await store.Fetch("absent", Ct);
        fetched.IsOk.ShouldBeTrue();
        fetched.Value.ShouldBeNull();
        (await store.Get("absent", Ct)).ShouldBeNull();
    }

    // S1
    [Fact]
    public async Task Search_returns_the_readable_items_and_each_unreadable_one()
    {
        var store = (IItemIndex)await WithOneCorrupt();
        var result = await store.Search(new ItemFilter(["open"]), Ct);
        result.Items.Select(i => i.Id).ShouldBe(["a", "b"]);
        var bad = result.Unreadable.ShouldHaveSingleItem();
        bad.Code.ShouldBe("corrupt-item");
        bad.Target.ShouldBe("bad");
        bad.Message.ShouldNotBeNullOrWhiteSpace();
    }

    // S2
    [Fact]
    public async Task Find_still_returns_only_the_readable_items()
    {
        var store = (IItemIndex)await WithOneCorrupt();
        (await store.Find(new ItemFilter(["open"]), Ct)).Select(i => i.Id).ShouldBe(["a", "b"]);
    }

    // N1
    [Fact]
    public async Task Search_with_nothing_corrupt_has_no_unreadable_entries()
    {
        var store = CreateStore();
        await SeedGood(store, "a", "open");
        var result = await ((IItemIndex)store).Search(new ItemFilter(), Ct);
        result.Items.Select(i => i.Id).ShouldBe(["a"]);
        result.Unreadable.ShouldBeEmpty();
    }
}
