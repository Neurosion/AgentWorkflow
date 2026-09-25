using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.WorkItems;

public sealed record Decision(
    string Question,
    IReadOnlyList<string> Options,
    ActorId AskedBy,
    DateTimeOffset AskedAt,
    string? Answer = null,
    ActorId? AnsweredBy = null,
    DateTimeOffset? AnsweredAt = null)
{
    public string Question { get; init => field = Require.NonBlank(value, nameof(Question)); } = Require.NonBlank(Question, nameof(Question));

    public IReadOnlyList<string> Options { get; init => field = ValueList<string>.From(value); } = ValueList<string>.From(Options);

    public string? Answer { get; init => field = Require.NullOrNonBlank(value, nameof(Answer)); } = Require.NullOrNonBlank(Answer, nameof(Answer));

    public bool IsPending => Answer is null;
}
