using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Persistence;

public class SpecificationTests
{
    private static readonly ISpecification<WorkItem> True = new FieldEquals<WorkItem>(WorkItemFields.Status, "backlog");
    private static readonly ISpecification<WorkItem> False = new FieldEquals<WorkItem>(WorkItemFields.Status, "done");

    private static readonly WorkItem Item = new(
        new WorkItemId("AGENTWF-US-001"),
        new ItemTypeName("task"),
        "Build it",
        new StateName("backlog"),
        parent: new WorkItemId("AGENTWF-US"),
        lease: new Lease(new ActorId("dev-1"), DateTimeOffset.UnixEpoch),
        tags: ["pipeline", "mcp"],
        relations: [new Relation(RelationKind.DependsOn, new WorkItemId("AGENTWF-US-000"))],
        sections: [new(new SectionName("Test Plan"), "- [ ] TP-45 evaluate")],
        priority: 2);

    [Theory]
    [InlineData("status", "backlog", true)]
    [InlineData("status", "done", false)]
    [InlineData("owner", "dev-1", true)]
    [InlineData("id", "AGENTWF-US-001", true)]
    [InlineData("title", "Build it", true)]
    [InlineData("priority", "2", true)]
    [InlineData("tags", "mcp", true)]
    [InlineData("type", "task", true)]
    [InlineData("type", "story", false)]
    [InlineData("parent", "AGENTWF-US", true)]
    public void FieldEquals_matches_field_value(string field, string value, bool expected) =>
        new FieldEquals<WorkItem>(WorkItemFields.All.Single(f => f.Name == field), value).IsSatisfiedBy(Item).ShouldBe(expected);

    [Fact]
    public void FieldEquals_on_absent_value_is_false() =>
        new FieldEquals<WorkItem>(WorkItemFields.Owner, "dev-1")
            .IsSatisfiedBy(new WorkItem(new WorkItemId("X-1"), new ItemTypeName("story"), "t",new StateName("backlog")))
            .ShouldBeFalse();

    [Theory]
    [InlineData("AGENTWF-US", true)]
    [InlineData("AGENTWF", false)]
    [InlineData("AGENTWF-US-001", false)]
    public void ChildOf_matches_direct_children_only(string parent, bool expected) =>
        WorkItemQuery.ChildOf(new WorkItemId(parent)).IsSatisfiedBy(Item).ShouldBe(expected);

    [Fact]
    public void ChildOf_is_FieldEquals_on_parent()
    {
        var spec = WorkItemQuery.ChildOf(new WorkItemId("AGENTWF-US"));

        (spec.Field, spec.Value).ShouldBe((WorkItemFields.Parent, "AGENTWF-US"));
    }

    [Fact]
    public void ChildOf_never_matches_a_root_item() =>
        WorkItemQuery.ChildOf(new WorkItemId("AGENTWF-US"))
            .IsSatisfiedBy(new WorkItem(new WorkItemId("X-1"), new ItemTypeName("story"), "t", new StateName("backlog")))
            .ShouldBeFalse();

    [Theory]
    [InlineData("parent")]
    [InlineData("child")]
    public void Hierarchy_RelationTo_refuses_in_memory_evaluation(string kind) =>
        Should.Throw<NotSupportedException>(() =>
            new RelationTo(new RelationKind(kind), new WorkItemId("AGENTWF-US")).IsSatisfiedBy(Item));

    [Theory]
    [InlineData(new[] { "done", "backlog" }, true)]
    [InlineData(new[] { "done" }, false)]
    [InlineData(new string[0], false)]
    public void FieldIn_matches_any_listed_value(string[] values, bool expected) =>
        new FieldIn<WorkItem>(WorkItemFields.Status, values).IsSatisfiedBy(Item).ShouldBe(expected);

    [Theory]
    [InlineData("mcp", true)]
    [InlineData("vault", false)]
    public void TagContains_matches_tag(string tag, bool expected) =>
        new TagContains(tag).IsSatisfiedBy(Item).ShouldBe(expected);

    [Theory]
    [InlineData("depends-on", "AGENTWF-US-000", true)]
    [InlineData("blocks", "AGENTWF-US-000", false)]
    [InlineData("depends-on", "AGENTWF-US-999", false)]
    public void RelationTo_matches_kind_and_target(string kind, string target, bool expected) =>
        new RelationTo(new RelationKind(kind), new WorkItemId(target)).IsSatisfiedBy(Item).ShouldBe(expected);

    [Fact]
    public void Multi_hop_RelationTo_refuses_in_memory_evaluation() =>
        Should.Throw<NotSupportedException>(() =>
            new RelationTo(RelationKind.DependsOn, new WorkItemId("AGENTWF-US-000"), hops: 2).IsSatisfiedBy(Item));

    [Fact]
    public void RelationTo_needs_at_least_one_hop() =>
        Should.Throw<ArgumentOutOfRangeException>(() => new RelationTo(RelationKind.DependsOn, new WorkItemId("X-1"), hops: 0));

    [Fact]
    public void Empty_And_is_true() => new And<WorkItem>().IsSatisfiedBy(Item).ShouldBeTrue();

    [Fact]
    public void Empty_Or_is_false() => new Or<WorkItem>().IsSatisfiedBy(Item).ShouldBeFalse();

    [Fact]
    public void And_needs_every_child() =>
        (new And<WorkItem>(True, True).IsSatisfiedBy(Item), new And<WorkItem>(True, False).IsSatisfiedBy(Item))
            .ShouldBe((true, false));

    [Fact]
    public void Or_needs_any_child() =>
        (new Or<WorkItem>(False, True).IsSatisfiedBy(Item), new Or<WorkItem>(False, False).IsSatisfiedBy(Item))
            .ShouldBe((true, false));

    [Fact]
    public void Not_negates() =>
        (new Not<WorkItem>(True).IsSatisfiedBy(Item), new Not<WorkItem>(False).IsSatisfiedBy(Item))
            .ShouldBe((false, true));

    [Fact]
    public void Nested_tree_evaluates() =>
        new And<WorkItem>(
                new Or<WorkItem>(False, new TagContains("mcp")),
                new Not<WorkItem>(new And<WorkItem>(True, False)),
                new RelationTo(RelationKind.DependsOn, new WorkItemId("AGENTWF-US-000")))
            .IsSatisfiedBy(Item)
            .ShouldBeTrue();
}
