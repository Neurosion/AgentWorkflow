using AgentWorkflow.Application.Context;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using Shouldly;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Application.Context;

// TP-89
public class ItemContextLoaderTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly InMemoryReader _reader = new();

    private ItemContextLoader Loader(int maxDepth = 8) => new(_reader, new HierarchyOptions(maxDepth));

    private async Task<LoadedItem> Load(string id, int maxDepth = 8) =>
        (await Loader(maxDepth).LoadAsync(new WorkItemId(id), Ct)).ShouldBeOfType<Outcome<LoadedItem>.Ok>().Value;

    [Fact]
    public async Task Loads_parent_ancestors_direct_children_and_dependencies_of_item_and_ancestors()
    {
        _reader.Add(
            Item("E", relations: [DependsOn("X")]),
            Item("S", parent: "E"),
            Item("T", "task", parent: "S", relations: [DependsOn("Y"), DependsOn("MISSING")]),
            Item("T-R1", "finding", "open", parent: "T"),
            Item("T-R1-F1", "flag", "open", parent: "T-R1"),
            Item("X", state: "done"),
            Item("Y", "task", "done", parent: "S"));
        _reader.Reports[new("T")] = new ReconcileReport([], [new(ViolationCode.LegacyFormat, "legacy", "T")]);

        var loaded = await Load("T");

        loaded.Token.ShouldBe(new ConcurrencyToken("v-T"));
        loaded.Context.Parent!.Id.Value.ShouldBe("S");
        loaded.Context.Ancestors.Select(a => a.Id.Value).ShouldBe(["S", "E"]);
        loaded.Context.Children.Select(c => c.Id.Value).ShouldBe(["T-R1"]);
        loaded.Dependencies.Select(d => d.Id.Value).ShouldBe(["Y", "X"], ignoreOrder: true);
        loaded.Context.Store.Warnings.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.LegacyFormat);
    }

    [Fact]
    public async Task Dependencies_follow_relations_of_any_kind_not_only_depends_on()
    {
        _reader.Add(
            Item("T", "task", parent: "S", relations: [new(new RelationKind("needs"), new WorkItemId("Y"))]),
            Item("S"),
            Item("Y", "task", "done", parent: "S"));

        (await Load("T")).Dependencies.Select(d => d.Id.Value).ShouldBe(["Y"]);
    }

    [Fact]
    public async Task Ancestor_walk_stops_one_past_max_depth_so_reconcile_reports_it()
    {
        _reader.Add(Item("A0"), Item("A1", parent: "A0"), Item("A2", parent: "A1"), Item("A3", parent: "A2"), Item("A4", parent: "A3"));

        var loaded = await Load("A4", maxDepth: 2);

        loaded.Context.Ancestors.Select(a => a.Id.Value).ShouldBe(["A3", "A2", "A1"]);
        new WorkflowPolicy(Guards(), new HierarchyOptions(2)).Reconcile(Definition, loaded.Context)
            .Blocking.ShouldContain(v => v.Code == ViolationCode.HierarchyCycle);
    }

    [Fact]
    public async Task Chain_within_max_depth_is_walked_to_the_top()
    {
        _reader.Add(Item("A0"), Item("A1", parent: "A0"), Item("A2", parent: "A1"));

        (await Load("A2", maxDepth: 2)).Context.Ancestors.Select(a => a.Id.Value).ShouldBe(["A1", "A0"]);
    }

    [Fact]
    public async Task Parent_cycle_terminates_with_the_revisit_kept()
    {
        _reader.Add(Item("A", parent: "B"), Item("B", parent: "A"));

        var loaded = await Load("A");

        loaded.Context.Ancestors.Select(a => a.Id.Value).ShouldBe(["B", "A"]);
        _reader.Gets.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Missing_parent_is_a_null_parent_and_reconcile_flags_illegal_child()
    {
        _reader.Add(Item("T", "task", parent: "GONE"));

        var loaded = await Load("T");

        loaded.Context.Parent.ShouldBeNull();
        new WorkflowPolicy(Guards()).Reconcile(Definition, loaded.Context)
            .Blocking.ShouldContain(v => v.Code == ViolationCode.IllegalChild);
    }

    [Fact]
    public async Task Missing_item_is_not_found()
    {
        var outcome = await Loader().LoadAsync(new WorkItemId("NOPE"), Ct);

        outcome.ShouldBeOfType<Outcome<LoadedItem>.Failed>().Violations.ShouldHaveSingleItem()
            .ShouldBe(new Violation(ViolationCode.NotFound, "Work item 'NOPE' was not found.", "NOPE"));
    }

    [Fact]
    public async Task Store_without_parent_queries_fails_rather_than_loading_no_children()
    {
        _reader.Add(Item("S"));
        _reader.Capabilities = new ProviderCapabilities([]);

        var outcome = await Loader().LoadAsync(new WorkItemId("S"), Ct);

        outcome.ShouldBeOfType<Outcome<LoadedItem>.Failed>().Violations.ShouldHaveSingleItem().Target.ShouldBe("field:parent");
        _reader.Gets.ShouldBeEmpty();
    }

    private static IGuardResolver Guards() => NSubstitute.Substitute.For<IGuardResolver>();
}
