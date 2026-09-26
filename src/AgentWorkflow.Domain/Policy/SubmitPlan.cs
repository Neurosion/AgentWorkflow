using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Domain.Policy;

// Every note a submit writes: new children first (ids reserved on Item), then updated children, Item last as the commit.
public sealed record SubmitPlan
{
    public SubmitPlan(WorkItem item, IEnumerable<ChildDraft> newChildren, IEnumerable<WorkItem> updatedChildren)
    {
        Item = item ?? throw new ArgumentNullException(nameof(item));
        NewChildren = ValueList<ChildDraft>.From(newChildren);
        UpdatedChildren = ValueList<WorkItem>.From(updatedChildren);
    }

    public WorkItem Item { get; }

    public IReadOnlyList<ChildDraft> NewChildren { get; }

    public IReadOnlyList<WorkItem> UpdatedChildren { get; }
}
