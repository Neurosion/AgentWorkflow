using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application;

public static class Session
{
    // Startup gate: a session without a known role and an actor must serve no tools.
    public static Outcome<Actor> Start(WorkflowDefinition def, string? role, string? actor)
    {
        ArgumentNullException.ThrowIfNull(def);
        var violations = new List<Violation>();
        RoleName? roleName = null;
        if (string.IsNullOrWhiteSpace(role))
        {
            violations.Add(new(ViolationCode.Rejected, "A session role is required (--role).", "role"));
        }
        else if (!RoleTools.Roles(def).Contains(roleName = new RoleName(role)))
        {
            violations.Add(new(ViolationCode.RoleDenied, $"Role '{role}' is not a session role of workflow '{def.Id}'.", role));
        }

        if (string.IsNullOrWhiteSpace(actor))
        {
            violations.Add(new(ViolationCode.Rejected, "A session actor is required (--actor).", "actor"));
        }

        return violations.Count == 0
            ? Outcome.Ok(new Actor(new ActorId(actor!), roleName!))
            : Outcome.Fail<Actor>(violations);
    }
}
