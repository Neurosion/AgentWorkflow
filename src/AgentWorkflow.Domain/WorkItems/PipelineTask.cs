using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.WorkItems;

// MalformedLease: raw store value when the lease shape is unreadable; Lease is then null (claimable).
// DependsOn mixes task and item ids; readiness resolves which is which.
public sealed record PipelineTask(
    TaskId Id,
    string Title,
    StateName Status,
    FileScope Scope,
    IReadOnlyList<string> DependsOn,
    Lease? Lease = null,
    string? MalformedLease = null)
{
    public string Title { get; init => field = Require.NonBlank(value, nameof(Title)); } = Require.NonBlank(Title, nameof(Title));

    public IReadOnlyList<string> DependsOn { get; init => field = ValueList<string>.From(value); } = ValueList<string>.From(DependsOn);
}
