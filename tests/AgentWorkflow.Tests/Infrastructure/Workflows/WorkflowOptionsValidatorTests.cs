using AgentWorkflow.Infrastructure.Workflows;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

public class WorkflowOptionsValidatorTests
{
    private readonly WorkflowOptionsValidator _validator = new();

    [Fact]
    public void Path_and_positive_lease_pass() =>
        _validator.Validate(null, new WorkflowOptions { Path = "kanban.workflow.yaml" }).Succeeded.ShouldBeTrue();

    [Theory]
    [InlineData("", 60, "Path")]
    [InlineData(" ", 60, "Path")]
    [InlineData("a.yaml", 0, "DefaultLeaseDuration")]
    [InlineData("a.yaml", -1, "DefaultLeaseDuration")]
    public void Blank_path_or_non_positive_lease_fails(string path, int leaseMinutes, string failure) =>
        _validator.Validate(null, new WorkflowOptions { Path = path, DefaultLeaseDuration = TimeSpan.FromMinutes(leaseMinutes) })
            .Failures.ShouldHaveSingleItem().ShouldContain(failure);
}
