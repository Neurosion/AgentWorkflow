namespace AgentWorkflow.Domain.Policy;

// Ancestor walks stop here; a deeper chain is reported as a cycle.
public sealed record HierarchyOptions
{
    public static HierarchyOptions Default { get; } = new(8);

    public HierarchyOptions(int maxDepth)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDepth, 1);
        MaxDepth = maxDepth;
    }

    public int MaxDepth { get; }
}
