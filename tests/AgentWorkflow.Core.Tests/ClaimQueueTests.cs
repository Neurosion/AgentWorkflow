using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using Shouldly;

namespace AgentWorkflow.Core.Tests;

public sealed class ClaimQueueTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ItemSnapshot Item(string id, string state, string? type = null, string? parent = null, long? priority = null, string? category = null)
    {
        var fields = new Dictionary<string, object?>();
        if (type is not null) fields[HierarchyFields.Type] = type;
        if (parent is not null) fields[HierarchyFields.Parent] = parent;
        if (priority is not null) fields[HierarchyFields.Priority] = priority;
        if (category is not null) fields["category"] = category;
        return new ItemSnapshot(id, state, fields, 0);
    }

    private static readonly ClaimRoute Ready = new("ready", "claim");
    private static readonly ClaimRoute Review = new("review", "claim");

    private static Task<QueueScan> Scan(Index index, IReadOnlyList<ClaimRoute> routes, ItemFilter? narrow = null) =>
        ClaimQueue.Scan(routes, index, "me", narrow, Ct);

    [Fact]
    public async Task Unreadable_items_of_every_state_are_reported_and_the_readable_ones_still_queue()
    {
        var index = new Index([Item("a", "ready"), Item("b", "review")]);
        index.Bad["ready"] = [new Violation("corrupt-item", "x", "bad-1")];
        index.Bad["review"] = [new Violation("corrupt-item", "y", "bad-2")];

        var scan = await Scan(index, [Ready, Review]);

        scan.Entries.Select(e => e.Item.Id).ShouldBe(["a", "b"]);
        scan.Unreadable.Select(v => v.Target).ShouldBe(["bad-1", "bad-2"]);
    }

    [Fact]
    public async Task A_candidate_with_a_dangling_parent_is_kept_and_sorts_as_unranked()
    {
        var index = new Index([Item("orphan", "ready", parent: "ghost", priority: 0), Item("ranked", "review", priority: 5), Item("plain", "ready")]);

        var scan = await Scan(index, [Ready, Review]);

        scan.Entries.Select(e => e.Item.Id).ShouldBe(["ranked", "orphan", "plain"]);
    }

    [Fact]
    public async Task Route_filters_keep_an_item_out_of_a_route_it_does_not_match()
    {
        var filtered = Ready with { Filters = [new RouteFilter("flag", "category", ["a", "b"])] };
        var index = new Index([Item("f-a", "ready", "flag", category: "a"), Item("f-z", "ready", "flag", category: "z"),
            Item("f-none", "ready", "flag"), Item("t", "ready", "task")]);

        var scan = await Scan(index, [filtered]);

        scan.Entries.Select(e => e.Item.Id).ShouldBe(["f-a", "t"]);
    }

    [Fact]
    public async Task An_item_is_listed_once_with_the_routes_of_its_state_in_definition_order()
    {
        var second = Ready with { Event = "second" };
        var index = new Index([Item("a", "ready"), Item("b", "review")]);

        var scan = await Scan(index, [Ready, Review, second]);

        scan.Entries.Select(e => e.Item.Id).ShouldBe(["a", "b"]);
        scan.Entries[0].Routes.Select(r => r.Event).ShouldBe(["claim", "second"]);
        scan.Entries[1].Routes.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Narrow_states_exclude_the_routes_of_other_states_without_listing_them()
    {
        var index = new Index([Item("a", "ready"), Item("b", "review")]);

        var scan = await Scan(index, [Ready, Review], new ItemFilter(["review"]));

        scan.Entries.Select(e => e.Item.Id).ShouldBe(["b"]);
        index.Listed.ShouldBe(["review"]);
    }

    [Fact]
    public async Task No_routes_list_nothing()
    {
        var index = new Index([Item("a", "ready")]);

        var scan = await Scan(index, []);

        scan.Entries.ShouldBeEmpty();
        index.Listed.ShouldBeEmpty();
    }

    // Lists by state; a missing parent is simply absent, as in a real store.
    private sealed class Index(IReadOnlyList<ItemSnapshot> items) : IItemIndex
    {
        public Dictionary<string, IReadOnlyList<Violation>> Bad { get; } = [];

        public List<string> Listed { get; } = [];

        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ItemSnapshot>>([.. items.Where(i => filter.States is null || filter.States.Contains(i.State))]);

        public async Task<FindResult> Search(ItemFilter filter, CancellationToken ct = default)
        {
            Listed.AddRange(filter.States ?? []);
            var bad = filter.States?.SelectMany(s => Bad.GetValueOrDefault(s) ?? []).ToList() ?? [];
            return new FindResult(await Find(filter, ct), bad);
        }
    }
}
