using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;
using static AgentWorkflow.Domain.WorkItems.WorkItemChange;

namespace AgentWorkflow.Tests.Domain.WorkItems;

public class WorkItemTaskTests
{
    private static readonly TaskId T1 = new("T1");
    private static readonly Lease TaskLease = new(Given.Actor, Given.Now.AddMinutes(30));

    [Fact]
    public void ClaimTask_leases_task_only()
    {
        var item = Given.Item(lease: Given.ItemLease, tasks: [Given.Task("T1"), Given.Task("T2")]);

        var claimed = item.ClaimTask(T1, TaskLease).ShouldBeOfType<Outcome<PipelineTask>.Ok>().Value;

        claimed.Lease.ShouldBe(TaskLease);
        item.Tasks.ShouldBe([claimed, Given.Task("T2")], ignoreOrder: false);
        item.Lease.ShouldBe(Given.ItemLease);
        item.PendingChanges.ShouldBe([new TaskUpserted(claimed)]);
    }

    [Fact]
    public void ClaimTask_clears_malformed_raw_value()
    {
        var item = Given.Item(tasks: [Given.Task("T1") with { MalformedLease = "expires: never" }]);

        item.ClaimTask(T1, TaskLease);

        item.Tasks[0].MalformedLease.ShouldBeNull();
    }

    [Fact]
    public void ReleaseTask_clears_task_lease_only()
    {
        var item = Given.Item(lease: Given.ItemLease, tasks: [Given.Task("T1", TaskLease)]);

        var released = item.ReleaseTask(T1).ShouldBeOfType<Outcome<PipelineTask>.Ok>().Value;

        released.Lease.ShouldBeNull();
        item.Tasks.ShouldBe([released]);
        item.Lease.ShouldBe(Given.ItemLease);
        item.PendingChanges.ShouldBe([new TaskUpserted(released)]);
    }

    [Fact]
    public void Unknown_task_fails_without_changes()
    {
        var item = Given.Item(tasks: [Given.Task("T1")]);

        item.ClaimTask(new TaskId("T9"), TaskLease).ShouldBeOfType<Outcome<PipelineTask>.Failed>()
            .Violations.Single().ShouldBe(new Violation(ViolationCode.NotFound, "Task 'T9' not found.", "T9"));
        item.ReleaseTask(new TaskId("T9")).ShouldBeOfType<Outcome<PipelineTask>.Failed>();
        item.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void UpsertTask_replaces_by_id_in_place()
    {
        var item = Given.Item(tasks: [Given.Task("T1"), Given.Task("T2")]);
        var revised = Given.Task("T1") with { Title = "Revised" };

        item.UpsertTask(revised);

        item.Tasks.ShouldBe([revised, Given.Task("T2")]);
        item.PendingChanges.ShouldBe([new TaskUpserted(revised)]);
    }

    [Fact]
    public void UpsertTask_appends_new_id()
    {
        var item = Given.Item(tasks: [Given.Task("T1")]);

        item.UpsertTask(Given.Task("T2"));

        item.Tasks.Select(t => t.Id.Value).ShouldBe(["T1", "T2"]);
    }

    [Fact]
    public void Duplicate_task_ids_are_rejected_on_construction() =>
        Should.Throw<ArgumentException>(() => Given.Item(tasks: [Given.Task("T1"), Given.Task("T1")]));

    [Fact]
    public void Malformed_lease_raw_values_are_kept_for_reconcile()
    {
        var item = Given.Item(malformedLease: "owner: x", tasks: [Given.Task("T1") with { MalformedLease = "expires: never" }]);

        item.Lease.ShouldBeNull();
        item.MalformedLease.ShouldBe("owner: x");
        item.Tasks[0].MalformedLease.ShouldBe("expires: never");
    }

    [Fact]
    public void Task_title_must_not_be_blank() =>
        Should.Throw<ArgumentException>(() => Given.Task("T1") with { Title = " " });
}
