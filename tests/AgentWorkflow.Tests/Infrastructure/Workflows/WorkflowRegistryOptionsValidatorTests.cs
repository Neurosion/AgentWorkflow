using AgentWorkflow.Infrastructure.Workflows;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

public class WorkflowRegistryOptionsValidatorTests
{
    private readonly WorkflowRegistryOptionsValidator _validator = new();

    [Fact]
    public void At_least_one_workflow_with_a_path_passes() =>
        _validator.Validate(null, new WorkflowRegistryOptions { Workflows = { ["default"] = new() { Path = "a.yaml" } } })
            .Succeeded.ShouldBeTrue();

    [Fact]
    public void No_workflows_fails() =>
        _validator.Validate(null, new WorkflowRegistryOptions()).Failures.ShouldHaveSingleItem().ShouldContain("at least one");

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Blank_path_for_an_id_fails(string path) =>
        _validator.Validate(null, new WorkflowRegistryOptions { Workflows = { ["default"] = new() { Path = path } } })
            .Failures.ShouldHaveSingleItem().ShouldContain("default");
}
