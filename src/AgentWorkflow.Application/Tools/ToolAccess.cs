using AgentWorkflow.Application.Flows;

namespace AgentWorkflow.Application.Tools;

// Per-role tool access, the one role gate every interface calls before any tool code runs.
public static class ToolAccess
{
    // Permitted by the role and registered in this build.
    public static Violation? Check(EngineAccess access, IReadOnlyCollection<string> registered, string role, string tool) =>
        registered.Contains(tool) && access.For(role).Contains(tool)
            ? null
            : new Violation(ViolationCode.RoleDenied, $"Role '{role}' may not call '{tool}'.", tool);
}
