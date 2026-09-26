using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// The only way stage output reaches the item; undeclared parts are rejected when applied.
public sealed record OutputMap(
    IReadOnlyDictionary<string, SectionName> Sections,
    IReadOnlyList<ActivityKind> Activities,
    IReadOnlyList<ActivityKind> Resolves,
    IReadOnlyList<RelationKind> Relations,
    IReadOnlyList<ItemTypeName> Children)
{
    public static OutputMap Empty { get; } = new(new Dictionary<string, SectionName>(), [], [], [], []);
}
