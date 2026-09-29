using AgentWorkflow.Infrastructure.Workflows;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

public class WorkflowOptionsValidatorTests
{
    private readonly WorkflowOptionsValidator _validator = new();

    [Fact]
    public void Positive_lease_and_limits_pass() =>
        _validator.Validate(null, new WorkflowOptions()).Succeeded.ShouldBeTrue();

    [Theory]
    [InlineData(0, "DefaultLeaseDuration")]
    [InlineData(-1, "DefaultLeaseDuration")]
    public void Non_positive_lease_fails(int leaseMinutes, string failure) =>
        _validator.Validate(null, new WorkflowOptions { DefaultLeaseDuration = TimeSpan.FromMinutes(leaseMinutes) })
            .Failures.ShouldHaveSingleItem().ShouldContain(failure);

    [Theory]
    [InlineData(0, 8, "MaxDefinitionLength")]
    [InlineData(1024, 0, "MaxDefinitionDepth")]
    public void Non_positive_yaml_limits_fail(int length, int depth, string failure) =>
        _validator.Validate(null, new WorkflowOptions { MaxDefinitionLength = length, MaxDefinitionDepth = depth })
            .Failures.ShouldHaveSingleItem().ShouldContain(failure);
}
