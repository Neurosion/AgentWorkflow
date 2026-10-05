using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Application.Enforcement.Claiming;

// A session claims only as its own role; claim_next and list_ready_work both refuse a different one.
public static class SessionRoleGate
{
    public static Violation? Check(Actor actor, string? role) =>
        role == actor.Role.Value
            ? null
            : new Violation(ViolationCode.RoleDenied, $"This session claims as '{actor.Role}', not '{role}'.", role);
}
