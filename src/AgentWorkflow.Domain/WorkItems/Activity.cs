using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.WorkItems;

public sealed record Activity(
    ActivityKind Kind,
    ActivityOutcome Outcome,
    string? Note,
    ActorId Actor,
    DateTimeOffset At,
    TaskId? Task = null,
    DateTimeOffset? ResolvedAt = null)
{
    public bool IsResolved => ResolvedAt is not null;
}
