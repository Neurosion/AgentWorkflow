using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;
using static AgentWorkflow.Domain.WorkItems.WorkItemChange;

namespace AgentWorkflow.Tests.Domain.WorkItems;

public class WorkItemTransitionTests
{
    [Fact]
    public void ApplyTransition_sets_state_and_records_who_and_when()
    {
        var item = Given.Item();
        var expected = new TransitionRecord(new StateName("architected"), Given.InReview, Given.Role, Given.Actor, Given.Now);

        item.ApplyTransition(Given.InReview, Given.Role, Given.Actor, Given.Now).ShouldBe(expected);

        item.State.ShouldBe(Given.InReview);
        item.Transitions.ShouldBe([expected]);
        item.PendingChanges.ShouldBe([new TransitionAppended(expected), new StateSet(Given.InReview)]);
    }

    [Fact]
    public void ApplyTransition_records_the_operation_in_one_change_set()
    {
        var item = Given.Item();
        var op = new OperationId("op-1");
        var expected = new TransitionRecord(new StateName("architected"), Given.InReview, Given.Role, Given.Actor, Given.Now, Op: op);

        item.ApplyTransition(Given.InReview, Given.Role, Given.Actor, Given.Now, op).ShouldBe(expected);

        item.Transitions.ShouldBe([expected]);
        item.PendingChanges.ShouldBe([new TransitionAppended(expected), new StateSet(Given.InReview)]);
    }

    [Fact]
    public void ApplyTransition_without_operation_leaves_op_null() =>
        Given.Item().ApplyTransition(Given.InReview, Given.Role, Given.Actor, Given.Now).Op.ShouldBeNull();

    [Fact]
    public void ApplyTransition_leaves_lease_alone()
    {
        var item = Given.Item(lease: Given.ItemLease);

        item.ApplyTransition(Given.InReview, Given.Role, Given.Actor, Given.Now);

        item.Lease.ShouldBe(Given.ItemLease);
    }

    [Fact]
    public void Claim_sets_item_lease_and_clears_malformed_raw_value()
    {
        var item = Given.Item(malformedLease: "owner: ???");

        item.Claim(Given.ItemLease);

        item.Lease.ShouldBe(Given.ItemLease);
        item.MalformedLease.ShouldBeNull();
        item.PendingChanges.ShouldBe([new LeaseSet(Given.ItemLease)]);
    }

    [Fact]
    public void Release_clears_item_lease_with_one_change()
    {
        var item = Given.Item(lease: Given.ItemLease);

        item.Release().ShouldBe(Outcome.Ok(Given.ItemLease));

        item.Lease.ShouldBeNull();
        item.PendingChanges.ShouldBe([new LeaseSet(null)]);
    }

    [Fact]
    public void Release_without_lease_fails_with_zero_changes()
    {
        var item = Given.Item();

        item.Release().ShouldBeOfType<Outcome<Lease>.Failed>().Violations.Single().Code.ShouldBe(ViolationCode.NotFound);
        item.PendingChanges.ShouldBeEmpty();
    }
}
