using System.Text.RegularExpressions;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application;

public static partial class Session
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
        else if (!ActorPattern().IsMatch(actor))
        {
            violations.Add(new(ViolationCode.Rejected, "The session actor (--actor) must be 1-64 of A-Z a-z 0-9 . _ -.", "actor"));
        }

        return violations.Count == 0
            ? Outcome.Ok(new Actor(new ActorId(actor!), roleName!))
            : Outcome.Fail<Actor>(violations);
    }

    // The actor is written into notes as a lease owner: a plain token can't break YAML, wikilinks or paths.
    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}\z")]
    private static partial Regex ActorPattern();
}
