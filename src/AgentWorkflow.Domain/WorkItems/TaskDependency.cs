using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.WorkItems;

// Task null = item dependency; Item equal to the owning item's id = same-item task dependency; else cross-item task.
public sealed record TaskDependency(WorkItemId Item, TaskId? Task = null)
{
    public WorkItemId Item { get; init => field = value ?? throw new ArgumentNullException(nameof(Item)); } =
        Item ?? throw new ArgumentNullException(nameof(Item));
}
