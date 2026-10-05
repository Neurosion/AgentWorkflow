using AgentWorkflow.Application.Enforcement.Claiming;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using Shouldly;

namespace AgentWorkflow.Tests.Application.Enforcement.Claiming;

public class SessionRoleGateTests
{
    private static readonly Actor Dev = new(new("dev-1"), new("dev"));

    [Fact]
    public void The_session_role_passes() => SessionRoleGate.Check(Dev, "dev").ShouldBeNull();

    [Theory]
    [InlineData("code-reviewer")]
    [InlineData("Dev")]
    [InlineData("")]
    [InlineData(null)]
    public void Any_other_role_is_denied_with_the_original_message(string? role) =>
        SessionRoleGate.Check(Dev, role).ShouldBe(
            new Violation(ViolationCode.RoleDenied, $"This session claims as 'dev', not '{role}'.", role));
}
