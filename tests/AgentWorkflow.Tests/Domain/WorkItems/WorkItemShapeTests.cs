using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;
using static AgentWorkflow.Domain.WorkItems.WorkItemChange;

namespace AgentWorkflow.Tests.Domain.WorkItems;

public class WorkItemShapeTests
{
    private static readonly WorkItemId Other = new("AGENTWF-US-002");

    [Fact]
    public void Priority_unset_by_default() =>
        Given.Item().Priority.ShouldBeNull();

    [Fact]
    public void Priority_comes_from_ctor() =>
        Given.Item(priority: 2).Priority.ShouldBe(2);

    [Fact]
    public void Priority_has_no_setter() =>
        typeof(WorkItem).GetProperty(nameof(WorkItem.Priority))!.SetMethod.ShouldBeNull();

    [Fact]
    public void TaskDependency_requires_item() =>
        Should.Throw<ArgumentNullException>(() => new TaskDependency(null!, new TaskId("T1")));

    [Fact]
    public void TaskDependency_without_task_is_item_dependency() =>
        new TaskDependency(Other).Task.ShouldBeNull();

    [Fact]
    public void Task_dependencies_compare_by_value()
    {
        TaskDependency[] deps = [new(Given.ItemId, new TaskId("T1")), new(Other), new(Other, new TaskId("T4"))];

        Given.Task("T2", dependsOn: deps).ShouldBe(Given.Task("T2", dependsOn: [.. deps]));
        Given.Task("T2", dependsOn: deps).ShouldNotBe(Given.Task("T2", dependsOn: deps[..2]));
    }

    [Fact]
    public void UpsertTask_records_typed_dependencies()
    {
        var item = Given.Item();
        var task = Given.Task("T2", dependsOn: [new TaskDependency(Given.ItemId, new TaskId("T1"))]);

        item.UpsertTask(task);

        item.Tasks.Single().DependsOn.ShouldBe([new TaskDependency(Given.ItemId, new TaskId("T1"))]);
        item.PendingChanges.ShouldBe([new TaskUpserted(task)]);
    }
}
