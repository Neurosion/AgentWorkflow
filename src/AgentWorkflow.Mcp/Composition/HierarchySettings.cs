using AgentWorkflow.Domain.Policy;

namespace AgentWorkflow.Mcp.Composition;

// Bindable mirror of the Domain's HierarchyOptions, which has no setters.
public sealed class HierarchySettings
{
    public int MaxDepth { get; set; } = HierarchyOptions.Default.MaxDepth;

    public int MaxItems { get; set; } = HierarchyOptions.Default.MaxItems;
}
