using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// The parent enters a To state only if its direct children satisfy the quantifier.
// Min blocks the vacuous pass over zero children.
public sealed record GateRule(
    ItemTypeName ParentType,
    IReadOnlyList<StateName> To,
    IReadOnlyList<ItemTypeName> ChildTypes,
    Quantifier Quantifier,
    StateSelector Selector,
    int Min = 0);
