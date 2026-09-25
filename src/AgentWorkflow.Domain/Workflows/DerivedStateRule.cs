using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

public sealed record DerivedStateRule(
    StateName Name,
    StateName State,
    ActivityKind ActivityKind,
    ActivityOutcome Outcome,
    bool UnresolvedOnly);
