using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

public abstract record DerivedCondition
{
    private DerivedCondition() { }

    // Latest activity of Kind decides, so a later pass supersedes an earlier one.
    public sealed record Activity(ActivityKind Kind, ActivityOutcome Outcome, bool UnresolvedOnly) : DerivedCondition;

    public sealed record Children(ItemTypeName Type, Quantifier Quantifier, StateSelector Selector) : DerivedCondition;
}
