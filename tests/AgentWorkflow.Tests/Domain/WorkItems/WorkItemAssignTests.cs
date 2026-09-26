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
}
