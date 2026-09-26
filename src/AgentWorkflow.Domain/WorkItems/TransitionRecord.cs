using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.WorkItems;

// Op set: the submit that also created children; this record is their commit marker.
public sealed record TransitionRecord(
    StateName From,
    StateName To,
    RoleName Role,
    ActorId Actor,
    DateTimeOffset At,
    OperationId? Op = null);
