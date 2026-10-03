using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// One type's state machine: states, and the claims, actions and rollup-fired transitions between them.
public sealed record ItemTypeDefinition(
    ItemTypeName Name,
    string? IdSuffix,
    StateName Initial,
    IReadOnlyList<StateDefinition> States,
    IReadOnlyList<TransitionDefinition> Transitions,
    IReadOnlyList<DerivedStateRule> DerivedRules,
    bool HasFileScope)
{
    public StateDefinition? StateOf(StateName name) => States.FirstOrDefault(s => s.Name == name);

    public bool IsDeclared(StateName name) => StateOf(name) is not null;

    public IEnumerable<TransitionDefinition> Claims => Transitions.Where(t => t.IsClaim);

    public TransitionDefinition? ClaimAt(StateName state) => Claims.FirstOrDefault(t => t.From == state);

    // What reclaims an item whose lease lapsed in this state.
    public TransitionDefinition? ExpiryAt(StateName state) => Transitions.FirstOrDefault(t => t.From == state && t.OnExpiry);

    // The claim that lands an item in this state; its context is what the holder reads there.
    public TransitionDefinition? ClaimInto(StateName state) =>
        Claims.FirstOrDefault(t => t.Target is TransitionTarget.State { Name: var name } && name == state);

    // A lease is required to act in a state some claim enters.
    public bool IsClaimed(StateName state) => Claims.Any(t => t.Target is TransitionTarget.State { Name: var name } && name == state);

    // F-50: only a role that could claim the item. Reserved roles never claim, so they never qualify.
    public bool IsAssignable(RoleName role) => Claims.Any(t => t.Roles.Contains(role));
}
