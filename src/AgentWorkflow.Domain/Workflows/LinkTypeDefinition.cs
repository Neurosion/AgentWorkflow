using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Values start at 1 so an unset (default) cardinality is detectable at load.
public enum LinkCardinality
{
    One = 1,
    Many = 2,
}

// A relation the workflow declares. Only the declared direction is stored; Inverse is how the target sees it.
// Blocking links hold their source until the target satisfies dependencies.
public sealed record LinkTypeDefinition(
    string Name,
    IReadOnlyList<ItemTypeName> Sources,
    IReadOnlyList<ItemTypeName> Targets,
    LinkCardinality Cardinality,
    bool AllowsCycles,
    string Inverse,
    bool Blocking)
{
    public IReadOnlyList<ItemTypeName> Sources { get; init; } = ValueList<ItemTypeName>.From(Sources);

    public IReadOnlyList<ItemTypeName> Targets { get; init; } = ValueList<ItemTypeName>.From(Targets);
}
