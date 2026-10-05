using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Domain.Policy;

// Every note a submit writes: new children first (ids reserved on Item), then updated children, effect targets, Item last as the commit.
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

    // New children addressed by key: they have no id yet, so links and parents name them by placeholder.
    public IReadOnlyList<ChildDraft> Pending => NewChildren.Where(d => d.Key is not null).ToList();

    // Item sections replaced by this submit; their text may carry {@key} markers still to expand.
    public IReadOnlyList<SectionName> WrittenSections { get; init => field = ValueList<SectionName>.From(value); } = ValueList<SectionName>.From([]);

    // Effect targets (EffectPlanner), written after updated children and before Item.
    public IReadOnlyList<WorkItem> EffectTargets { get; init => field = ValueList<WorkItem>.From(value); } = ValueList<WorkItem>.From([]);

    // Every relation target the submit writes (relations part, new and updated children), for existence checks before any write.
    public IReadOnlyList<PlannedLink> Links { get; init => field = ValueList<PlannedLink>.From(value); } = ValueList<PlannedLink>.From([]);
}
