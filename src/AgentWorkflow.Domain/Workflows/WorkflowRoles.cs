using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Roles with built-in meaning; every other role name comes from the definition.
public static class WorkflowRoles
{
    // The engine acting on a condition: rollup advances and the status changes effects make. Never an agent, so no stage may own it.
    public static readonly RoleName System = new("system");

    public static IReadOnlyList<RoleName> Reserved { get; } = [System];
}
