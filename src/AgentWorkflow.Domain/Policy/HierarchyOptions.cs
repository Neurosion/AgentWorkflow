namespace AgentWorkflow.Domain.Policy;

// MaxDepth bounds ancestor walks and nesting inside one `items` list; MaxItems bounds that list's length.
public sealed record HierarchyOptions
{
    public const int DefaultMaxItems = 100;

    public static HierarchyOptions Default { get; } = new(8);

    public HierarchyOptions(int maxDepth, int maxItems = DefaultMaxItems)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDepth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxItems, 1);
        MaxDepth = maxDepth;
        MaxItems = maxItems;
    }

    public int MaxDepth { get; }

    public int MaxItems { get; }
}
