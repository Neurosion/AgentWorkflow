using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

// Which notes name which parent: the only source of the child relation (never read from the parent note).
public sealed class ChildIndex(IEnumerable<(WorkItemId Child, WorkItemId Parent)> pairs)
{
    private readonly ILookup<WorkItemId, WorkItemId> _children = pairs.ToLookup(p => p.Parent, p => p.Child);

    public static ChildIndex Empty { get; } = new([]);

    public IReadOnlyList<WorkItemId> ChildrenOf(WorkItemId parent) => [.. _children[parent].Distinct()];
}
