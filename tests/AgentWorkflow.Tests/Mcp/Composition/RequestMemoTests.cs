using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Composition;

// AGENTWF-US-237: inside RequestMemo.Begin the ResilientStore lists its inner store at most once and serves later reads from that
// listing; writes keep the memo in step, a refusal or a rival's token clears it, and outside a scope every read reaches the store.
public sealed class RequestMemoTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Counting _inner = new();
    private readonly ResilientStore _store;

    public RequestMemoTests()
    {
        _inner.Store.Seed(Item("a1", "a"));
        _inner.Store.Seed(Item("a2", "a"));
        _inner.Store.Seed(Item("b1", "b"));
        _store = ResilientStore.Wrap(_inner, new FireRetryOptions());
    }

    private static ItemSnapshot Item(string id, string state) => new(id, state, new Dictionary<string, object?> { ["title"] = id }, 0);

    private static ItemFilter In(string state) => new([state]);

    private static IEnumerable<string> Ids(IEnumerable<ItemSnapshot> items) => items.Select(i => i.Id);

    // Counts reads that reach the in-memory store.
    private sealed class Counting : IStateStore, IItemIndex, IItemCreator, IItemDeleter, IItemRestorer, IItemLeaser, IIdCounter
    {
        public InMemoryStateStore Store { get; } = new();

        public int Finds { get; private set; }

        public int Gets { get; private set; }

        public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct)
        {
            Gets++;
            return Store.Get(itemId, ct);
        }

        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default)
        {
            Finds++;
            return Store.Find(filter, ct);
        }

        public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
            Store.Apply(itemId, expectedToken, ops, ct);

        public Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default) => Store.Create(seed, ct);

        public Task<Outcome<bool>> Delete(string itemId, long expectedToken, CancellationToken ct = default) => Store.Delete(itemId, expectedToken, ct);

        public Task<Outcome<ItemSnapshot>> Restore(ItemSnapshot image, long expectedToken, CancellationToken ct = default) =>
            Store.Restore(image, expectedToken, ct);

        public Task<Outcome<LeaseHandle>> Acquire(string itemId, string owner, TimeSpan ttl, CancellationToken ct = default) =>
            Store.Acquire(itemId, owner, ttl, ct);

        public Task<Outcome<bool>> Release(LeaseHandle handle, CancellationToken ct = default) => Store.Release(handle, ct);

        public Task<Outcome<long>> Next(string key, long floor, CancellationToken ct = default) => Store.Next(key, floor, ct);

        public Task<Outcome<bool>> Release(string key, long number, CancellationToken ct = default) => Store.Release(key, number, ct);
    }

    private async Task<long> TokenOf(string id) => (await _inner.Store.Get(id, Ct))!.Token;

    [Fact]
    public async Task Outside_a_request_every_read_reaches_the_store()
    {
        await _store.Find(new ItemFilter(), Ct);
        await _store.Find(new ItemFilter(), Ct);
        await _store.Get("a1", Ct);

        (_inner.Finds, _inner.Gets).ShouldBe((2, 1));
    }

    [Fact]
    public async Task One_listing_answers_every_later_find_and_get_in_the_request()
    {
        using var _ = RequestMemo.Begin();

        var all = await _store.Find(new ItemFilter(), Ct);
        var inA = await _store.Find(In("a"), Ct);
        var again = await _store.Find(new ItemFilter(), Ct);
        var got = await _store.Get("b1", Ct);

        Ids(all).ShouldBe(["a1", "a2", "b1"]);
        Ids(inA).ShouldBe(["a1", "a2"]);
        Ids(again).ShouldBe(["a1", "a2", "b1"]);
        got!.State.ShouldBe("b");
        (_inner.Finds, _inner.Gets).ShouldBe((1, 0));
    }

    [Fact]
    public async Task A_filtered_find_before_any_listing_asks_the_store_once_per_filter()
    {
        using var _ = RequestMemo.Begin();

        await _store.Find(In("a"), Ct);
        var repeat = await _store.Find(In("a"), Ct);
        await _store.Find(In("b"), Ct);
        await _store.Get("a2", Ct);

        Ids(repeat).ShouldBe(["a1", "a2"]);
        (_inner.Finds, _inner.Gets).ShouldBe((2, 0));
    }

    // A presence-only filter is still a filter: it must not stand in for the listing later unfiltered Finds answer from.
    [Fact]
    public async Task A_presence_filter_before_any_listing_asks_the_store_and_is_not_taken_for_the_listing()
    {
        _inner.Store.Seed(new ItemSnapshot("l1", "a", new Dictionary<string, object?> { [LeaseFields.Expires] = "2026-01-01T00:00:00Z" }, 0));
        using var _ = RequestMemo.Begin();

        var leased = await _store.Find(new ItemFilter(Present: [LeaseFields.Expires]), Ct);
        var repeat = await _store.Find(new ItemFilter(Present: [LeaseFields.Expires]), Ct);
        var all = await _store.Find(new ItemFilter(), Ct);

        Ids(leased).ShouldBe(["l1"]);
        Ids(repeat).ShouldBe(["l1"]);
        Ids(all).ShouldBe(["a1", "a2", "b1", "l1"]);
        _inner.Finds.ShouldBe(2);
    }

    [Fact]
    public async Task Concurrent_listings_in_one_request_share_one_store_call()
    {
        using var _ = RequestMemo.Begin();

        var lists = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => _store.Find(new ItemFilter(), Ct)));

        lists.ShouldAllBe(l => l.Count == 3);
        _inner.Finds.ShouldBe(1);
    }

    [Fact]
    public async Task A_get_of_an_id_the_listing_lacked_asks_the_store_and_sees_a_rivals_create()
    {
        using var _ = RequestMemo.Begin();
        await _store.Find(new ItemFilter(), Ct);
        _inner.Store.Seed(Item("c1", "a"));

        var got = await _store.Get("c1", Ct);

        got.ShouldNotBeNull();
        _inner.Gets.ShouldBe(1);
    }

    [Fact]
    public async Task Writes_through_the_store_are_seen_by_later_reads_without_asking_it_again()
    {
        using var _ = RequestMemo.Begin();
        await _store.Find(new ItemFilter(), Ct);

        (await _store.Apply("a1", await TokenOf("a1"), [new SetState("b")], Ct)).IsOk.ShouldBeTrue();
        (await _store.Create(Item("c1", "b"), Ct)).IsOk.ShouldBeTrue();
        (await _store.Delete("b1", await TokenOf("b1"), Ct)).IsOk.ShouldBeTrue();
        var inB = await _store.Find(In("b"), Ct);
        var gone = await _store.Get("b1", Ct);

        Ids(inB).ShouldBe(["a1", "c1"]);
        gone.ShouldBeNull();
        _inner.Finds.ShouldBe(1);
    }

    [Fact]
    public async Task A_refused_write_clears_the_memo_so_the_next_read_asks_the_store()
    {
        using var _ = RequestMemo.Begin();
        await _store.Find(new ItemFilter(), Ct);
        (await _inner.Store.Apply("a1", await TokenOf("a1"), [new SetState("b")], Ct)).IsOk.ShouldBeTrue();

        (await _store.Apply("a1", 0, [new SetState("c")], Ct)).IsOk.ShouldBeFalse();
        var inB = await _store.Find(In("b"), Ct);

        Ids(inB).ShouldBe(["a1", "b1"]);
        _inner.Finds.ShouldBe(2);
    }

    [Fact]
    public async Task A_token_read_that_disagrees_with_the_memo_clears_it()
    {
        using var _ = RequestMemo.Begin();
        await _store.Find(new ItemFilter(), Ct);
        (await _inner.Store.Apply("a1", await TokenOf("a1"), [new SetState("b")], Ct)).IsOk.ShouldBeTrue();

        await _store.Tokens(["a1"], Ct);
        var gets = _inner.Gets;
        var fresh = await _store.Get("a1", Ct);

        fresh!.State.ShouldBe("b");
        _inner.Gets.ShouldBe(gets + 1);
    }

    [Fact]
    public async Task A_refused_lease_clears_the_memo()
    {
        using var _ = RequestMemo.Begin();
        await _store.Find(new ItemFilter(), Ct);
        (await _inner.Store.Acquire("a1", "rival", TimeSpan.FromMinutes(1), Ct)).IsOk.ShouldBeTrue();

        (await _store.Acquire("a1", "me", TimeSpan.FromMinutes(1), Ct)).IsOk.ShouldBeFalse();
        await _store.Find(new ItemFilter(), Ct);

        _inner.Finds.ShouldBe(2);
    }

    [Fact]
    public async Task A_nested_begin_shares_the_outer_memo_and_ending_it_keeps_the_outer_open()
    {
        using var outer = RequestMemo.Begin();
        var memo = RequestMemo.Current;
        using (RequestMemo.Begin())
        {
            RequestMemo.Current.ShouldBeSameAs(memo);
            await _store.Find(new ItemFilter(), Ct);
        }
        await _store.Find(new ItemFilter(), Ct);

        RequestMemo.Current.ShouldBeSameAs(memo);
        _inner.Finds.ShouldBe(1);
    }

    [Fact]
    public async Task Work_that_outlives_its_request_reads_the_store()
    {
        var release = new TaskCompletionSource();
        Task<IReadOnlyList<ItemSnapshot>> late;
        using (RequestMemo.Begin())
        {
            await _store.Find(new ItemFilter(), Ct);
            late = Task.Run(async () =>
            {
                await release.Task;
                return await _store.Find(new ItemFilter(), Ct);
            }, Ct);
        }
        _inner.Store.Seed(Item("c1", "a"));
        release.SetResult();

        Ids(await late).ShouldContain("c1");
        RequestMemo.Current.ShouldBeNull();
        _inner.Finds.ShouldBe(2);
    }

    [Fact]
    public async Task A_second_request_sees_a_write_made_outside_the_first()
    {
        using (RequestMemo.Begin()) await _store.Find(new ItemFilter(), Ct);
        (await _inner.Store.Apply("a1", await TokenOf("a1"), [new SetState("b")], Ct)).IsOk.ShouldBeTrue();

        using var _ = RequestMemo.Begin();
        var inB = await _store.Find(In("b"), Ct);

        Ids(inB).ShouldBe(["a1", "b1"]);
    }

    // AC2: a plan's overlay over the memo-backed store filters after merging its own writes, so a later Find sees each move.
    [Fact]
    public async Task Within_one_plan_items_moved_in_moved_out_created_and_deleted_are_seen_by_a_later_find()
    {
        using var _ = RequestMemo.Begin();
        await _store.Find(new ItemFilter(), Ct);
        (await _store.Delete("a2", await TokenOf("a2"), Ct)).IsOk.ShouldBeTrue();
        var plan = new OverlayStore(_store);
        (await plan.Find(In("b"), Ct)).Count.ShouldBe(1);

        (await plan.Apply("a1", await TokenOf("a1"), [new SetState("b")], Ct)).IsOk.ShouldBeTrue();
        (await plan.Apply("b1", await TokenOf("b1"), [new SetState("a")], Ct)).IsOk.ShouldBeTrue();
        (await plan.Create(Item("c1", "b"), Ct)).IsOk.ShouldBeTrue();
        var inB = await plan.Find(In("b"), Ct);
        var inA = await plan.Find(In("a"), Ct);

        Ids(inB).ShouldBe(["a1", "c1"]);
        Ids(inA).ShouldBe(["b1"]);
        _inner.Finds.ShouldBe(1);
    }
}
