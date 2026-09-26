using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

public sealed record StateDefinition(
    StateName Name,
    StateKind Kind,
    bool SatisfiesDependencies = false,
    bool SatisfiesSiblings = false);
