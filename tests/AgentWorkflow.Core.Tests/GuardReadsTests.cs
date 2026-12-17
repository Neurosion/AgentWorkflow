using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Guards read only the items they check, by id: no full listing, and under the planning overlay only those ids enter the read set.
public sealed class GuardReadsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, object?> Satisfying = new() { ["task"] = new List<object?> { "done" } };

    private static ItemSnapshot Item(string id, string state, string? parent = null, string[]? dependsOn = null, string[]? blockedBy = null)
    {
        var f = new Dictionary<string, object?> { [HierarchyFields.Type] = "task" };
        if (parent is not null) f[HierarchyFields.Parent] = parent;
        if (dependsOn is not null) f[Relations.Key] = new Dictionary<string, object?> { ["depends-on"] = dependsOn.Cast<object?>().ToList() };
        if (blockedBy is not null) f[HierarchyFields.BlockedBy] = blockedBy.Cast<object?>().ToList();
        return new ItemSnapshot(id, state, f, 1);
    }

    private static CountingStore World(params ItemSnapshot[] items)
    {
        var inner = new InMemoryStateStore();
        foreach (var i in items) inner.Seed(i);
        inner.Seed(Item("bystander", "open"));
        return new CountingStore(inner);
    }

    private static async Task<Outcome<CommandResult>> Run(ICommandSource source, string command, IItemIndex index, ItemSnapshot item, params (string, object?)[] inputs)
    {
        var spec = source.Specs().Single(s => s.Name == command);
        var context = new CommandContext(item, "x", inputs.ToDictionary(p => p.Item1, p => p.Item2), new DiscardWrites(), index);
        return await spec.Run(context, Ct);
    }

    [Fact]
    public async Task Deps_satisfied_on_an_item_without_targets_reads_no_other_item()
    {
        var item = Item("a", "open");
        var store = World(item);

        var result = await Run(new HierarchyCommands(), "deps-satisfied", store, item, ("link", "depends-on"), ("satisfying", Satisfying));

        result.Value!.Value.ShouldBe(true);
        store.Finds.ShouldBe(0);
        store.Gets.ShouldBeEmpty();
    }

    [Fact]
    public async Task Deps_satisfied_reads_only_the_targets_by_id()
    {
        var item = Item("a", "open", dependsOn: ["t1", "t2"]);
        var store = World(item, Item("t1", "done"), Item("t2", "open"));

        var result = await Run(new HierarchyCommands(), "deps-satisfied", store, item, ("link", "depends-on"), ("satisfying", Satisfying));

        result.Violation!.Code.ShouldBe("link-unsatisfied");
        store.Finds.ShouldBe(0);
        store.Gets.ShouldBe(["t1", "t2"]);
    }

    [Fact]
    public async Task Deps_satisfied_with_ancestors_reads_the_parent_chain_and_its_targets()
    {
        var item = Item("a", "open", parent: "p");
        var store = World(item, Item("p", "open", parent: "g", dependsOn: ["t1"]), Item("g", "open"), Item("t1", "done"));

        var result = await Run(new HierarchyCommands(), "deps-satisfied", store, item,
            ("link", "depends-on"), ("satisfying", Satisfying), ("ancestors", true));

        result.Value!.Value.ShouldBe(true);
        store.Finds.ShouldBe(0);
        store.Gets.ShouldBe(["p", "g", "t1"]);
    }

    [Fact]
    public async Task Deps_satisfied_names_a_missing_target_as_before()
    {
        var item = Item("a", "open", dependsOn: ["gone"]);
        var store = World(item);

        var result = await Run(new HierarchyCommands(), "deps-satisfied", store, item, ("link", "depends-on"), ("satisfying", Satisfying));

        result.Violation!.Code.ShouldBe("unknown-dependency");
        store.Finds.ShouldBe(0);
    }

    [Fact]
    public async Task Blocked_by_mode_reads_only_the_blockers()
    {
        var item = Item("a", "open", blockedBy: ["b1"]);
        var free = Item("f", "open");
        var store = World(item, free, Item("b1", "done"));

        (await Run(new HierarchyCommands(), "deps-satisfied", store, item, ("states", new[] { "done" }))).Value!.Value.ShouldBe(true);
        (await Run(new HierarchyCommands(), "deps-satisfied", store, free, ("states", new[] { "done" }))).Value!.Value.ShouldBe(true);

        store.Finds.ShouldBe(0);
        store.Gets.ShouldBe(["b1"]);
    }

    [Fact]
    public async Task Parent_in_reads_only_the_parent()
    {
        var item = Item("a", "open", parent: "p");
        var store = World(item, Item("p", "open"));

        (await Run(new HierarchyCommands(), "parent-in", store, item, ("states", new[] { "open" }))).Value!.Value.ShouldBe(true);

        store.Finds.ShouldBe(0);
        store.Gets.ShouldBe(["p"]);
    }

    [Fact]
    public async Task Links_in_reads_only_the_targets()
    {
        var item = Item("a", "open", dependsOn: ["t1"]);
        var store = World(item, Item("t1", "done"));

        (await Run(new LinkCommands(), "links-in", store, item, ("kind", "depends-on"), ("states", "done"))).Value!.Value.ShouldBe(true);

        store.Finds.ShouldBe(0);
        store.Gets.ShouldBe(["t1"]);
    }

    [Fact]
    public async Task Under_the_overlay_the_read_set_holds_only_the_ids_the_guard_used()
    {
        var item = Item("a", "open", dependsOn: ["t1"]);
        var store = World(item, Item("t1", "done"), Item("other", "open"));
        var overlay = new OverlayStore(store);

        await Run(new HierarchyCommands(), "deps-satisfied", overlay, item, ("link", "depends-on"), ("satisfying", Satisfying));

        overlay.Reads().Select(r => r.ItemId).ShouldBe(["t1"]);
        store.Finds.ShouldBe(0);
    }

    private sealed class DiscardWrites : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }

    private sealed class CountingStore(InMemoryStateStore inner) : IStateStore, IItemIndex
    {
        public List<string> Gets { get; } = [];

        public int Finds { get; private set; }

        public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct)
        {
            Gets.Add(itemId);
            return inner.Get(itemId, ct);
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
