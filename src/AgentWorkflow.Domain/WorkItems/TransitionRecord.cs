using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.WorkItems;

// Task set: From/To are task statuses, not item states.
// Op set: the submit that also created children; this record is their commit marker.
public sealed record TransitionRecord(
    StateName From,
    StateName To,
    RoleName Role,
    ActorId Actor,
    DateTimeOffset At,
    TaskId? Task = null,
    OperationId? Op = null);
