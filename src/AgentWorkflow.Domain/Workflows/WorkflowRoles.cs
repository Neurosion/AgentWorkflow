using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Roles with built-in meaning; every other role name comes from the definition.
public static class WorkflowRoles
{
    // Fires advance rules. Never an agent, so no stage may own it.
    public static readonly RoleName Rollup = new("rollup");

    // Fires the status changes transition effects make on their targets. Never an agent either.
    public static readonly RoleName Effect = new("effect");

    public static IReadOnlyList<RoleName> Reserved { get; } = [Rollup, Effect];
}
