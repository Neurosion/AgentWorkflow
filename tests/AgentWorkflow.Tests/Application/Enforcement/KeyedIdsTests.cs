using AgentWorkflow.Application.Enforcement.Submitting;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;

namespace AgentWorkflow.Tests.Application.Enforcement;

public class KeyedIdsTests
{
    private static ChildDraft Draft(int i, bool nested) =>
        new(new ItemTypeName("task"), "t", new StateName("backlog"), nested ? EntryKeys.Placeholder($"k{i - 1}") : new WorkItemId("S"),
            new(new OperationId("op"), new StateName("s")), FileScope.Empty, [], [], $"k{i}");

    [Fact]
    public void A_chain_far_deeper_than_any_stack_is_ordered_parent_first()
    {
        const int Depth = 200_000;
        var drafts = Enumerable.Range(0, Depth).Select(i => Draft(i, nested: i > 0)).Reverse().ToList();

        var order = KeyedIds.ParentFirst(drafts);

        order.Count.ShouldBe(Depth);
        order.Select(i => drafts[i].Key).ShouldBe(Enumerable.Range(0, Depth).Select(i => $"k{i}"));
    }

    [Fact]
    public void A_parent_cycle_is_a_programming_error_not_a_hang()
    {
        var a = new ChildDraft(new ItemTypeName("task"), "t", new StateName("backlog"), EntryKeys.Placeholder("b"), new(new OperationId("op"), new StateName("s")), FileScope.Empty, [], [], "a");
        var b = new ChildDraft(new ItemTypeName("task"), "t", new StateName("backlog"), EntryKeys.Placeholder("a"), new(new OperationId("op"), new StateName("s")), FileScope.Empty, [], [], "b");

        Should.Throw<InvalidOperationException>(() => KeyedIds.ParentFirst([a, b]));
    }
}
