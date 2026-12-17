using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using Shouldly;

namespace AgentWorkflow.Core.Tests;

public sealed class ItemOrderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ItemSnapshot Item(string id, string? parent = null, object? priority = null)
    {
        var fields = new Dictionary<string, object?>();
        if (parent is not null) fields[HierarchyFields.Parent] = parent;
        if (priority is not null) fields[HierarchyFields.Priority] = priority;
        return new ItemSnapshot(id, "ready", fields, 0);
    }

    private static Probe Store(params ItemSnapshot[] items)
    {
        var inner = new InMemoryStateStore();
        foreach (var item in items) inner.Seed(item);
        return new Probe(inner);
    }

    private static async Task<List<string>> Sorted(Probe store, params string[] ids)
    {
        var items = new List<ItemSnapshot>();
        foreach (var id in ids) items.Add((await store.Get(id, Ct))!);
        var sorted = await ItemOrder.Sort(items, ItemOrder.Default, new OrderContext(store, ""), Ct);
        return [.. sorted.Select(i => i.Id)];
    }

    [Fact]
    public async Task Top_level_items_sort_by_own_priority_unset_last_then_id()
    {
        var store = Store(Item("c", priority: 2L), Item("a"), Item("b", priority: 1.5), Item("d", priority: 1L), Item("e"));

        var order = await Sorted(store, "a", "b", "c", "d", "e");

        order.ShouldBe(["d", "b", "c", "a", "e"]);
    }

    [Fact]
    public async Task A_child_sorts_by_its_top_level_parent_and_ignores_its_own_priority()
    {
        var store = Store(Item("S1", priority: 1L), Item("S2", priority: 2L),
            Item("T-a", "S2", 0L), Item("T-b", "S1", 9L));

        var order = await Sorted(store, "T-a", "T-b");

        order.ShouldBe(["T-b", "T-a"]);
    }

    [Fact]
    public async Task A_grandchild_uses_the_top_level_ancestor_and_ignores_the_intermediate_priority()
    {
        var store = Store(Item("S1", priority: 1L), Item("S2", priority: 2L),
            Item("C1", "S1", 5L), Item("G1", "C1", 7L), Item("C2", "S2"));

        var order = await Sorted(store, "C2", "G1");

        order.ShouldBe(["G1", "C2"]);
    }

    [Fact]
    public async Task A_child_of_an_unranked_parent_sorts_as_unset_not_first_despite_its_own_priority()
    {
        var store = Store(Item("S1"), Item("S2", priority: 3L), Item("T-a", "S1", 0L), Item("T-b", "S2"));

        var order = await Sorted(store, "T-a", "T-b");

        order.ShouldBe(["T-b", "T-a"]);
    }

    [Fact]
    public async Task A_missing_unreadable_or_cyclic_ancestry_sorts_as_unset_and_keeps_the_candidate()
    {
        var store = Store(Item("S1", priority: 1L), Item("T-ok", "S1"), Item("T-missing", "ghost", 0L),
            Item("T-bad", "corrupt", 0L), Item("corrupt", priority: 0L), Item("X", "Y", 0L), Item("Y", "X", 0L));
        store.Unreadable.Add("corrupt");

        var order = await Sorted(store, "T-bad", "T-missing", "T-ok", "X");

        order.ShouldBe(["T-ok", "T-bad", "T-missing", "X"]);
    }

    [Fact]
    public async Task Effective_reports_the_top_level_priority_per_id()
    {
        var store = Store(Item("S1", priority: 4L), Item("T", "S1", 0L), Item("U"));
        var items = new[] { (await store.Get("T", Ct))!, (await store.Get("U", Ct))!, (await store.Get("S1", Ct))! };

        var effective = await ItemOrder.Effective(items, store, Ct);

        effective.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => (p.Key, p.Value)).ToList()
            .ShouldBe([("S1", 4d), ("T", 4d), ("U", null)]);
    }

    [Fact]
    public async Task Ten_children_of_one_story_read_the_parent_once()
    {
        var items = new List<ItemSnapshot> { Item("S1", priority: 1L) };
        items.AddRange(Enumerable.Range(0, 10).Select(n => Item($"T{n:00}", "S1")));
        var store = Store([.. items]);

        var order = await Sorted(store, [.. items.Skip(1).Select(i => i.Id)]);

        order.Count.ShouldBe(10);
        store.Gets.ShouldBe(["S1"]);
        store.Finds.ShouldBe(0);
    }

    [Fact]
    public async Task A_cheap_listing_index_is_listed_once_after_the_by_id_threshold()
    {
        var items = new List<ItemSnapshot>();
        for (var n = 0; n < 12; n++) items.Add(Item($"S{n:00}", priority: (long)n));
        var children = Enumerable.Range(0, 12).Select(n => Item($"T{n:00}", $"S{n:00}")).ToList();
        var store = Store([.. items, .. children]);
        store.Cheap = true;

        var order = await Sorted(store, [.. children.Select(c => c.Id)]);

        order.Count.ShouldBe(12);
        store.Finds.ShouldBe(1);
        store.Gets.Count.ShouldBe(ItemReads.ListingThreshold);
    }

    private static ItemSnapshot Stamped(string id, long? createdAt, object? priority = null, string? holder = null, DateTimeOffset? expires = null)
    {
        var fields = new Dictionary<string, object?>();
        if (priority is not null) fields[HierarchyFields.Priority] = priority;
        if (createdAt is not null) fields[SystemParts.CreatedAt] = createdAt;
        if (holder is not null) fields[LeaseFields.ClaimedBy] = holder;
        if (expires is not null) fields[LeaseFields.Expires] = expires.Value.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
        return new ItemSnapshot(id, "ready", fields, 0);
    }

    private static async Task<List<string>> Default(string actor, Dictionary<string, int>? backs, IReadOnlyList<OrderKey> keys, params ItemSnapshot[] items)
    {
        var store = Store(items);
        var sorted = await ItemOrder.Sort(items, keys, new OrderContext(store, actor, backs, new FixedClock()), Ct);
        return [.. sorted.Select(i => i.Id)];
    }

    [Fact]
    public async Task Same_priority_orders_oldest_first_then_unstamped_first_then_id()
    {
        var order = await Default("a", null, ItemOrder.Default,
            Stamped("US-2", 300, 1L), Stamped("US-30", 50, 1L), Stamped("US-1", 100, 1L), Stamped("US-50", null, 1L), Stamped("US-40", null, 1L));

        order.ShouldBe(["US-40", "US-50", "US-30", "US-1", "US-2"]);
    }

    [Fact]
    public async Task A_ranked_item_beats_an_older_unranked_one()
    {
        var order = await Default("a", null, ItemOrder.Default, Stamped("old", 100), Stamped("ranked", 900, 5L), Stamped("older", 50));

        order.ShouldBe(["ranked", "older", "old"]);
    }

    [Fact]
    public async Task Held_items_come_first_while_the_lease_is_live()
    {
        var future = new FixedClock().UtcNow.AddHours(1);
        var past = new FixedClock().UtcNow.AddHours(-1);
        ItemSnapshot[] Items(DateTimeOffset expires) =>
            [Stamped("U", 1, holder: "r-a1", expires: expires), Stamped("V", 1, 1L), Stamped("W", 1, 1L, "r-a2", future)];

        (await Default("r-a1", null, ItemOrder.Default, Items(future))).ShouldBe(["U", "V", "W"]);
        (await Default("r-a2", null, ItemOrder.Default, Items(future))).ShouldBe(["W", "V", "U"]);
        (await Default("r-a1", null, ItemOrder.Default, Items(past))).ShouldBe(["V", "W", "U"]);
    }

    [Fact]
    public async Task Send_backs_descending_lead_then_the_default_keys()
    {
        IReadOnlyList<OrderKey> keys = [new OrderKey("send-backs", true), .. ItemOrder.Default];
        var backs = new Dictionary<string, int> { ["A"] = 3, ["B"] = 3, ["C"] = 5, ["D"] = 3 };

        var order = await Default("a", backs, keys, Stamped("A", 10), Stamped("B", 20, 1L), Stamped("C", 90), Stamped("D", 30));

        order.ShouldBe(["C", "B", "A", "D"]);
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class Probe(InMemoryStateStore inner) : IStateStore, IItemIndex
    {
        public List<string> Gets { get; } = [];

        public int Finds { get; private set; }

        public HashSet<string> Unreadable { get; } = [];

        public bool Cheap { get; set; }

        public bool ListingIsCheap => Cheap;

        public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) => inner.Get(itemId, ct);

        public async Task<Outcome<ItemSnapshot?>> Fetch(string itemId, CancellationToken ct)
        {
            Gets.Add(itemId);
            if (Unreadable.Contains(itemId)) return Outcome<ItemSnapshot?>.Fail("corrupt-item", $"{itemId} unreadable");
            return Outcome.Ok(await inner.Get(itemId, ct));
        }

        public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
            inner.Apply(itemId, expectedToken, ops, ct);

        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default)
        {
            Finds++;
            return inner.Find(filter, ct);
        }
    }
}
