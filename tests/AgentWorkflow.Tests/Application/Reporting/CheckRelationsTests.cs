using AgentWorkflow.Application.Reporting;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Tests.Application.Context;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using Shouldly;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Application.Reporting;

public class CheckRelationsTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static Task<Outcome<RelationCheckView>> Run(IWorkItemReader reader, int maxItems = 1000) =>
        new CheckRelations(reader, Sample(), new ReportingOptions { MaxItems = maxItems }).RunAsync(Ct);

    private static async Task<RelationCheckView> Check(InMemoryReader reader, int maxItems = 1000) =>
        (await Run(reader, maxItems)).ShouldBeOfType<Outcome<RelationCheckView>.Ok>().Value;

    private static WorkItem Story() => Item("S");

    private static WorkItem Task(string id, string state = "backlog", string? parent = "S", params Relation[] relations) =>
        Item(id, "task", state, parent, relations);

    // TC14
    [Fact]
    public async Task A_relation_to_a_missing_item_is_a_dangling_relation()
    {
        var view = await Check(new InMemoryReader().Add(Story(), Task("S-T1", relations: DependsOn("X-9"))));

        view.Findings.ShouldBe([new RelationFindingView("dangling-relation", "S-T1", "backlog", "X-9", "depends-on")]);
    }

    // TC15
    [Fact]
    public async Task A_parentless_item_of_a_type_that_needs_a_parent_is_a_missing_parent()
    {
        var view = await Check(new InMemoryReader().Add(Task("T1", parent: null)));

        view.Findings.ShouldBe([new RelationFindingView("missing-parent", "T1", "backlog", null, null)]);
    }

    // TC16
    [Fact]
    public async Task A_parent_that_matches_no_item_is_an_unknown_parent()
    {
        var view = await Check(new InMemoryReader().Add(Task("GONE-T1", parent: "GONE")));

        view.Findings.ShouldBe([new RelationFindingView("unknown-parent", "GONE-T1", "backlog", "GONE", null)]);
    }

    // TC17
    [Fact]
    public async Task The_lint_writes_nothing()
    {
        var vault = new FakeVault();
        vault.Add("S", Notes.Typed("story", "backlog")).Add("S-T1", Notes.Typed("task", "backlog", "parent: \"[[GONE]]\""));

        (await Run(vault.Reader())).ShouldBeOfType<Outcome<RelationCheckView>.Ok>().Value.Findings.ShouldHaveSingleItem();

        vault.Writes.ShouldBeEmpty();
    }

    // TC18
    [Fact]
    public async Task An_unchanged_store_gives_the_same_view_twice()
    {
        var reader = new InMemoryReader().Add(Story(), Task("S-T1", relations: DependsOn("X-9")), Task("T2", parent: null));

        var (first, second) = (await Check(reader), await Check(reader));

        (second.Truncated, second.Scanned).ShouldBe((first.Truncated, first.Scanned));
        second.Findings.ShouldBe(first.Findings);
    }

    // TC19
    [Fact]
    public async Task A_store_whose_links_all_resolve_has_no_findings()
    {
        var view = await Check(new InMemoryReader().Add(Story(), Task("S-T1"), Task("S-T2", relations: DependsOn("S-T1"))));

        view.Findings.ShouldBeEmpty();
        view.Scanned.ShouldBe(3);
    }

    // TC20
    [Fact]
    public async Task Obsolete_items_with_dangling_links_are_listed_with_their_state()
    {
        var view = await Check(new InMemoryReader().Add(
            Story(),
            Task("S-T3", "obsolete", relations: DependsOn("S-T1")),
            Task("S-T4", "obsolete", relations: DependsOn("S-T2")),
            Task("S-T8", "obsolete", relations: DependsOn("S-T1")),
            Task("S-T9", "obsolete", relations: DependsOn("S-T2"))));

        view.Findings.Select(f => (f.Item, f.ItemState, f.Target)).ShouldBe(
            [("S-T3", "obsolete", "S-T1"), ("S-T4", "obsolete", "S-T2"), ("S-T8", "obsolete", "S-T1"), ("S-T9", "obsolete", "S-T2")]);
    }

    // TC21 (extra: the missing-parent rule comes from the definition's child rules, not a named type)
    [Fact]
    public async Task A_parentless_item_of_a_type_that_cannot_be_a_child_is_not_a_finding()
    {
        (await Check(new InMemoryReader().Add(Story()))).Findings.ShouldBeEmpty();
    }

    // TC22 (extra: references and hierarchy are derived, never stored links)
    [Fact]
    public async Task References_and_hierarchy_relations_are_not_dangling()
    {
        var item = Task("S-T1", relations: [new Relation(RelationKind.References, new("X-9")), new Relation(RelationKind.Child, new("X-8"))]);

        (await Check(new InMemoryReader().Add(Story(), item))).Findings.ShouldBeEmpty();
    }

    // TC23 (extra: the cap is stated, and an id past it is still resolved by a read)
    [Fact]
    public async Task A_scan_past_the_cap_is_truncated_and_does_not_misreport_unscanned_targets()
    {
        var reader = new InMemoryReader().Add(Story(), Task("S-T1", relations: DependsOn("S-T2")), Task("S-T2"));

        var view = await Check(reader, maxItems: 2);

        (view.Truncated, view.Scanned).ShouldBe((true, 2));
        view.Findings.ShouldBeEmpty();
    }
}
