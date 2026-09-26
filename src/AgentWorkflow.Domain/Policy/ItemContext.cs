using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Domain.Policy;

// Pre-fetched by the use case so policy stays sync and pure.
// Ancestors nearest first, as walked (a cycle's revisit or an over-deep chain included, for reconcile);
// [0] is the parent. Store carries the adapter's read annotations.
public sealed record ItemContext
{
    public ItemContext(
        WorkItem item,
        IEnumerable<WorkItem>? ancestors = null,
        IEnumerable<WorkItem>? children = null,
        ReconcileReport? store = null,
        WorkItem? cause = null)
    {
        Item = item ?? throw new ArgumentNullException(nameof(item));
        Ancestors = ValueList<WorkItem>.From(ancestors ?? []);
        Children = ValueList<WorkItem>.From(children ?? []);
        Store = store ?? ReconcileReport.Empty;
        Cause = cause;
    }

    public WorkItem Item { get; }

    public IReadOnlyList<WorkItem> Ancestors { get; }

    public IReadOnlyList<WorkItem> Children { get; }

    public ReconcileReport Store { get; }

    // The item named by the last record's Cause, if read; null means unknown, never uncommitted.
    public WorkItem? Cause { get; }

    public WorkItem? Parent => Ancestors.Count > 0 ? Ancestors[0] : null;

    // Rollups see direct children whose creating submit committed; a stray grandchild or a torn create is ignored.
    public IEnumerable<WorkItem> CommittedChildren =>
        Children.Where(c => c.Parent == Item.Id && IsCommitted(c, Item));

    // The parent's transition record carrying the child's Op is the commit marker.
    public static bool IsCommitted(WorkItem child, WorkItem parent) =>
        child.Origin is not { } origin || parent.Transitions.Any(t => t.Op == origin.Op);
}
