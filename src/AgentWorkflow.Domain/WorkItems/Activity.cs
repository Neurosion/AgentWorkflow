using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.WorkItems;

public sealed record Activity(
    ActivityKind Kind,
    ActivityOutcome Outcome,
    string? Note,
    ActorId Actor,
    DateTimeOffset At,
    DateTimeOffset? ResolvedAt = null,
    IReadOnlyList<FindingRecord>? Findings = null,
    ActivityRef? Ref = null)
{
    public IReadOnlyList<FindingRecord> Findings { get; init => field = ValueList<FindingRecord>.From(value ?? []); } =
        ValueList<FindingRecord>.From(Findings ?? []);

    public bool IsResolved => ResolvedAt is not null;
}
