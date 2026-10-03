using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Sets fields and/or records an activity on every target the selector matches, filtered by type (none = any) then by States in each target's own type.
// Relation names which relation a Related target follows.
public sealed record EffectDefinition(
    EffectTarget Target,
    IReadOnlyList<ItemTypeName> Types,
    StateSelector? States,
    IReadOnlyDictionary<ItemField, IValueExpression> Set)
{
    public IReadOnlyList<ItemTypeName> Types { get; init; } = ValueList<ItemTypeName>.From(Types);

    public RelationKind? Relation { get; init; }

    public RecordPayload? Record { get; init; }
}
