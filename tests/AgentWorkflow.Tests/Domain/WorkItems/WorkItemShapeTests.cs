using AgentWorkflow.Domain.WorkItems;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.WorkItems;

public class WorkItemShapeTests
{
    [Fact]
    public void Priority_unset_by_default() =>
        Given.Item().Priority.ShouldBeNull();

    [Fact]
    public void Priority_comes_from_ctor() =>
        Given.Item(priority: 2).Priority.ShouldBe(2);

    [Fact]
    public void Priority_is_set_only_by_command() =>
        typeof(WorkItem).GetProperty(nameof(WorkItem.Priority))!.SetMethod!.IsPublic.ShouldBeFalse();
}
