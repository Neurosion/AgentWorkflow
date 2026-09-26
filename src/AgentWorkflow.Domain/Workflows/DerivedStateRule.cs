using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Holds iff the item is in State (when set) and every condition holds; rules sharing a name are OR'd.
public sealed record DerivedStateRule(StateName Name, StateName? State, IReadOnlyList<DerivedCondition> Conditions);
