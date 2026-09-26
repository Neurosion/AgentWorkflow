using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

public sealed record TransitionDefinition(
    StateName From,
    TransitionTarget Target,
    TriggerName Trigger,
    IReadOnlyList<RoleName> Roles,
    OutputMatch? When,
    IReadOnlyList<GuardRef> Guards);
