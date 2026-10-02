using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

public abstract record DerivedCondition
{
    private DerivedCondition() { }

    // Latest activity of Kind decides, so a later pass supersedes an earlier one.
    public sealed record Activity(ActivityKind Kind, ActivityOutcome Outcome, bool UnresolvedOnly) : DerivedCondition;

    // Held = an unexpired lease exists, whoever holds it.
    public sealed record Lease(bool Held) : DerivedCondition;

    public sealed record Children(ItemTypeName Type, Quantifier Quantifier, StateSelector Selector) : DerivedCondition;
}
