using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;
using static AgentWorkflow.Domain.WorkItems.WorkItemChange;

namespace AgentWorkflow.Tests.Domain.WorkItems;

public class WorkItemAssignTests
{
    [Fact]
    public void Assign_sets_and_null_clears_the_assignee()
    {
        var item = Given.Item();

        item.Assign(Given.Role);
        item.Assignee.ShouldBe(Given.Role);
        item.Assign(null);

        item.Assignee.ShouldBeNull();
        item.PendingChanges.ShouldBe([new AssigneeSet(Given.Role), new AssigneeSet(null)]);
    }

    [Fact]
    public void SetPriority_records_the_change()
    {
        var item = Given.Item(priority: 5);

        item.SetPriority(1);

        item.Priority.ShouldBe(1);
        item.PendingChanges.ShouldBe([new PrioritySet(1)]);
    }

    [Fact]
    public void ApplyTransition_records_the_causing_item()
    {
        var cause = new WorkItemId("AGENTWF-US-001-CR1");

        var record = Given.Item().ApplyTransition(Given.InReview, Given.Role, Given.Actor, Given.Now, new OperationId("op-1"), cause);

        record.Cause.ShouldBe(cause);
    }

    private static WorkItem Assigned()
    {
        var item = Given.Item();
        item.Assign(Given.Role);
        return item;
    }

    [Fact]
    public void ApplyTransition_clears_the_assignee_with_one_change_entry()
    {
        var item = Assigned();

        item.ApplyTransition(Given.InReview, new RoleName("code-reviewer"), Given.Actor, Given.Now);

        item.Assignee.ShouldBeNull();
        item.PendingChanges.OfType<AssigneeSet>().ShouldBe([new AssigneeSet(Given.Role), new AssigneeSet(null)]);
    }

    [Fact]
    public void ApplyTransition_keeping_the_assignee_leaves_it_and_records_no_assignee_change()
    {
        var item = Assigned();

        item.ApplyTransition(Given.InReview, Given.Role, Given.Actor, Given.Now, keepAssignee: true);

        item.Assignee.ShouldBe(Given.Role);
        item.PendingChanges.OfType<AssigneeSet>().ShouldBe([new AssigneeSet(Given.Role)]);
    }

    [Fact]
    public void ApplyTransition_on_an_unassigned_item_succeeds_and_records_no_assignee_change()
    {
        var item = Given.Item();

        item.ApplyTransition(Given.InReview, Given.Role, Given.Actor, Given.Now);

        item.Assignee.ShouldBeNull();
        item.PendingChanges.OfType<AssigneeSet>().ShouldBeEmpty();
    }
}
