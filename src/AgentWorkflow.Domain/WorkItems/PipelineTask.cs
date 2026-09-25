using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.WorkItems;

// MalformedLease: raw store value when the lease shape is unreadable; Lease is then null (claimable).
public sealed record PipelineTask(
    TaskId Id,
    string Title,
    StateName Status,
    FileScope Scope,
    IReadOnlyList<TaskDependency> DependsOn,
    Lease? Lease = null,
    string? MalformedLease = null)
{
    public string Title { get; init => field = Require.NonBlank(value, nameof(Title)); } = Require.NonBlank(Title, nameof(Title));

    public IReadOnlyList<TaskDependency> DependsOn { get; init => field = ValueList<TaskDependency>.From(value); } =
        ValueList<TaskDependency>.From(DependsOn);
}
