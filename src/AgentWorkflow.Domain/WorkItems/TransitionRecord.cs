using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.WorkItems;

// Task set: From/To are task statuses, not item states.
public sealed record TransitionRecord(
    StateName From,
    StateName To,
    RoleName Role,
    ActorId Actor,
    DateTimeOffset At,
    TaskId? Task = null);
