using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Sets fields on every target the selector matches, filtered by type (none = any) then by States in each target's own type.
public sealed record EffectDefinition(
    EffectTarget Target,
    IReadOnlyList<ItemTypeName> Types,
    StateSelector? States,
    IReadOnlyDictionary<ItemField, IValueExpression> Set)
{
    public IReadOnlyList<ItemTypeName> Types { get; init; } = ValueList<ItemTypeName>.From(Types);
}
