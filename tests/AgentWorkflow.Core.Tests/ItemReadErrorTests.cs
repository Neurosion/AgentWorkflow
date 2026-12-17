using Shouldly;
namespace AgentWorkflow.Core.Tests;

// AGENTWF-US-287: an item that cannot be read (its own error, not an outage) is not an absent item. A create that failed releases its
// id only on proof the item is absent; ItemReads hands the read error to the walk and lists only where listing is cheap.
public sealed class ItemReadErrorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Violation ReadError = new("obsidian-error", "boom");

    private sealed class Stub(Outcome<ItemSnapshot?> fetched, IReadOnlyList<ItemSnapshot>? listing = null, bool cheap = false) : IStateStore, IItemIndex
    {
        public bool ListingIsCheap => cheap;

        public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) => Task.FromResult(fetched.Value);

        public Task<Outcome<ItemSnapshot?>> Fetch(string itemId, CancellationToken ct) => Task.FromResult(fetched);

        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) => Task.FromResult(listing ?? []);

        public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class Counter : IIdCounter
    {
        public int Releases { get; private set; }

        public Task<Outcome<long>> Next(string key, long floor, CancellationToken ct = default) => Task.FromResult(Outcome.Ok(1L));

        public Task<Outcome<bool>> Release(string key, long number, CancellationToken ct = default)
        {
            Releases++;
            return Task.FromResult(Outcome.Ok(true));
        }
    }

    private sealed class Refusing : IFireEngine
    {
        public Task<Outcome<FireResult>> Fire(Event @event, CancellationToken ct = default) => Task.FromResult(Outcome<FireResult>.Fail("refused", "no"));
    }

    private static async Task<int> ReleasesAfterFailedCreate(Outcome<ItemSnapshot?> fetched)
    {
        var counter = new Counter();
        var rules = new Dictionary<string, RootIdRule> { ["story"] = new RootIdRule("S-", 4) };
        var creation = new ItemCreation(new Refusing(), new Stub(fetched), rules, counter);

        (await creation.Create("story", "dev", "me", null, Ct)).IsOk.ShouldBeFalse();

        return counter.Releases;
    }

    [Fact]
    public async Task A_failed_create_keeps_its_id_when_the_item_cannot_be_read() =>
        (await ReleasesAfterFailedCreate(Outcome<ItemSnapshot?>.Fail(ReadError))).ShouldBe(0);

    [Fact]
    public async Task A_failed_create_releases_its_id_when_the_item_is_absent() =>
        (await ReleasesAfterFailedCreate(Outcome.Ok<ItemSnapshot?>(null))).ShouldBe(1);

    [Fact]
    public async Task A_walk_returns_the_read_error_of_an_item()
    {
        var fetched = await new ItemReads(new Stub(Outcome<ItemSnapshot?>.Fail(ReadError))).Fetch("a", Ct);

        fetched.Violation.ShouldBe(ReadError);
    }

    // The overlay records every listed item in the plan read set, so a walk over it reads by id however long it is.
    [Fact]
    public async Task A_long_walk_over_an_overlay_reads_by_id_and_widens_no_read_set()
    {
        var inner = new InMemoryStateStore();
        for (var i = 0; i < 30; i++) inner.Seed(new ItemSnapshot($"i{i}", "s", new Dictionary<string, object?>(), 0));
        var overlay = new OverlayStore(inner);
        var reads = new ItemReads(overlay);

        for (var i = 0; i < 12; i++) (await reads.Fetch($"i{i}", Ct)).Value.ShouldNotBeNull();

        overlay.Reads().Count.ShouldBe(12);
    }

    [Fact]
    public async Task A_listing_with_a_repeated_id_does_not_throw()
    {
        var twice = new ItemSnapshot("a", "s", new Dictionary<string, object?>(), 0);
        var reads = new ItemReads(new Stub(Outcome.Ok<ItemSnapshot?>(null), [twice, twice], cheap: true));

        for (var i = 0; i <= ItemReads.ListingThreshold; i++) await reads.Fetch($"x{i}", Ct);

        (await reads.Fetch("a", Ct)).Value.ShouldBe(twice);
    }
}
