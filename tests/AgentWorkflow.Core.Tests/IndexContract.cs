using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Behaviours every IItemIndex must meet.
public abstract class IndexContract
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract IItemIndex Create();

    protected abstract Task Seed(IItemIndex index, string id, string state, Dictionary<string, object?> fields);

    private static Dictionary<string, object?> F(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private async Task<IItemIndex> Populated()
    {
        var index = Create();
        await Seed(index, "c", "open", F(("parent", "p1"), ("n", 2L)));
        await Seed(index, "a", "open", F(("parent", "p1"), ("n", 1L), ("ratio", 1.5)));
        await Seed(index, "B1", "done", F(("parent", "p2"), ("n", 2.0)));
        await Seed(index, "b2", "done", F(("parent", "p1"), ("tags", new List<object?> { "x", 1L })));
        return index;
    }

    private async Task<string[]> Ids(IItemIndex index, ItemFilter filter) =>
        (await index.Find(filter, Ct)).Select(i => i.Id).ToArray();

    [Fact]
    public async Task Empty_filter_returns_all_ordinal_by_id() =>
        (await Ids(await Populated(), new ItemFilter())).ShouldBe(["B1", "a", "b2", "c"]);

    [Fact]
    public async Task Empty_collections_are_no_constraint() =>
        (await Ids(await Populated(), new ItemFilter([], new Dictionary<string, object?>()))).ShouldBe(["B1", "a", "b2", "c"]);

    [Fact]
    public async Task State_set_filters()
    {
        var index = await Populated();
        (await Ids(index, new ItemFilter(["done"]))).ShouldBe(["B1", "b2"]);
        (await Ids(index, new ItemFilter(["done", "open"]))).ShouldBe(["B1", "a", "b2", "c"]);
        (await Ids(index, new ItemFilter(["nope"]))).ShouldBeEmpty();
    }

    [Fact]
    public async Task Field_equality_and_state_combine()
    {
        var index = await Populated();
        (await Ids(index, new ItemFilter(Fields: F(("parent", "p1"))))).ShouldBe(["a", "b2", "c"]);
        (await Ids(index, new ItemFilter(["open"], F(("parent", "p1"))))).ShouldBe(["a", "c"]);
        (await Ids(index, new ItemFilter(["open"], F(("parent", "p1"), ("n", 2L))))).ShouldBe(["c"]);
    }

    [Fact]
    public async Task Numbers_compare_by_value_across_types()
    {
        var index = await Populated();
        (await Ids(index, new ItemFilter(Fields: F(("n", 2L))))).ShouldBe(["B1", "c"]);
        (await Ids(index, new ItemFilter(Fields: F(("n", 2.0))))).ShouldBe(["B1", "c"]);
        (await Ids(index, new ItemFilter(Fields: F(("n", 2))))).ShouldBe(["B1", "c"]);
        (await Ids(index, new ItemFilter(Fields: F(("ratio", 1.5))))).ShouldBe(["a"]);
        (await Ids(index, new ItemFilter(Fields: F(("n", 3L))))).ShouldBeEmpty();
    }

    [Fact]
    public async Task Missing_field_and_wrong_type_do_not_match()
    {
        var index = await Populated();
        (await Ids(index, new ItemFilter(Fields: F(("ghost", "x"))))).ShouldBeEmpty();
        (await Ids(index, new ItemFilter(Fields: F(("n", "2"))))).ShouldBeEmpty();
    }

    [Fact]
    public async Task List_fields_compare_elementwise() =>
        (await Ids(await Populated(), new ItemFilter(Fields: F(("tags", new List<object?> { "x", 1 }))))).ShouldBe(["b2"]);

    [Fact]
    public async Task Present_keeps_items_whose_field_holds_a_non_empty_value()
    {
        var index = Create();
        await Seed(index, "set", "open", F(("lease", "2026-01-01T00:00:00Z")));
        await Seed(index, "num", "done", F(("lease", 0L)));
        await Seed(index, "empty", "open", F(("lease", "")));
        await Seed(index, "unset", "open", F(("lease", null)));
        await Seed(index, "none", "open", F(("n", 1L)));

        (await Ids(index, new ItemFilter(Present: ["lease"]))).ShouldBe(["num", "set"]);
        (await Ids(index, new ItemFilter(["open"], Present: ["lease"]))).ShouldBe(["set"]);
    }

    [Fact]
    public async Task Find_on_empty_store_is_empty() =>
        (await Ids(Create(), new ItemFilter())).ShouldBeEmpty();
}
