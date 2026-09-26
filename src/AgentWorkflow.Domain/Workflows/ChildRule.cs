using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

public sealed record ChildRule(ItemTypeName Parent, ItemTypeName Child)
{
    // Expanded to every declared type at load.
    public static readonly ItemTypeName AnyParent = new("*");

    internal static IReadOnlyList<ChildRule> Expand(IEnumerable<ChildRule> rules, IEnumerable<ItemTypeName> types) =>
        rules
            .SelectMany(r => r.Parent == AnyParent ? types.Select(t => r with { Parent = t }) : [r])
            .Distinct()
            .ToList()
            .AsReadOnly();
}
