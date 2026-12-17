using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Read-set verify (Plan.cs step 1) costs one store call when the store reads tokens in a batch (IItemTokenReader), however large the
// read set; a store without the capability still verifies through Get.
public sealed class ReadSetVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (InMemoryStateStore Inner, CountingStore Store, List<ItemSnapshot> Items) World(int count)
    {
        var inner = new InMemoryStateStore();
        var items = Enumerable.Range(0, count).Select(i => new ItemSnapshot($"i{i:D4}", "open", new Dictionary<string, object?>(), 1)).ToList();
        foreach (var item in items) inner.Seed(item);
        return (inner, new CountingStore(inner), items);
    }

    private static Plan PlanOf(IEnumerable<ItemSnapshot> reads, ItemSnapshot moved) =>
        new("p1", [new PlannedStep(moved.Id, moved.Token, [new SetState("done")])], [],
            reads.Select(r => new ReadEntry(r.Id, r.Token)).ToList(), [], [], []);

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task Verify_reads_the_whole_read_set_in_one_store_call(int count)
    {
        var (inner, store, items) = World(count);

        var result = await ExecutorComposition.Build<Plan>(store, new InMemoryPlanLog()).Execute(PlanOf(items, items[0]), Ct);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        store.TokenCalls.ShouldBe(1);
        store.Gets.ShouldBe(0);
        (await inner.Get(items[0].Id, Ct))!.State.ShouldBe("done");
    }

    [Fact]
    public async Task A_read_item_that_no_longer_exists_is_plan_stale_and_writes_nothing()
    {
        var (inner, store, items) = World(3);
        var plan = PlanOf(items, items[0]);
        (await inner.Delete(items[2].Id, items[2].Token, Ct)).IsOk.ShouldBeTrue();

        var result = await ExecutorComposition.Build<Plan>(store, new InMemoryPlanLog()).Execute(plan, Ct);

        result.Violation!.Code.ShouldBe("plan-stale");
        result.Violation.Message.ShouldContain(items[2].Id);
        (await inner.Get(items[0].Id, Ct))!.State.ShouldBe("open");
    }

    [Fact]
    public async Task A_read_item_whose_token_changed_is_plan_stale_and_writes_nothing()
    {
        var (inner, store, items) = World(3);
        var plan = PlanOf(items, items[0]);
        (await inner.Apply(items[1].Id, items[1].Token, [new SetField("x", 1L)], Ct)).IsOk.ShouldBeTrue();

        var result = await ExecutorComposition.Build<Plan>(store, new InMemoryPlanLog()).Execute(plan, Ct);

        result.Violation!.Code.ShouldBe("plan-stale");
        result.Violation.Message.ShouldContain(items[1].Id);
        (await inner.Get(items[0].Id, Ct))!.State.ShouldBe("open");
    }

    [Fact]
    public async Task Per_item_tokens_leave_out_missing_items()
    {
        var (inner, _, items) = World(2);

        var tokens = await new PerItemTokens(inner).Tokens([items[0].Id, "missing"], Ct);

        tokens.ShouldBe(new Dictionary<string, long> { [items[0].Id] = items[0].Token });
    }

    // Counts reads; Tokens answers from Get on the inner store so a test sees one batch call, not the per-item reads behind it.
    private sealed class CountingStore(InMemoryStateStore inner) : IStateStore, IItemIndex, IItemTokenReader
    {
        public int Gets { get; private set; }

        public int TokenCalls { get; private set; }

        public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct)
        {
            Gets++;
            return inner.Get(itemId, ct);
        }

        public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
            inner.Apply(itemId, expectedToken, ops, ct);

        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) => inner.Find(filter, ct);

        public Task<IReadOnlyDictionary<string, long>> Tokens(IReadOnlyCollection<string> itemIds, CancellationToken ct = default)
        {
            TokenCalls++;
            return new PerItemTokens(inner).Tokens(itemIds, ct);
        }
    }
}
