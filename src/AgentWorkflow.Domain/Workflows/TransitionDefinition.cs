using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

public sealed record TransitionDefinition(
    StateName From,
    TransitionTarget Target,
    TriggerName Trigger,
    IReadOnlyList<RoleName> Roles,
    OutputMatch? When,
    IReadOnlyList<GuardRef> Guards)
{
    public IReadOnlyList<EffectDefinition> Effects { get; init => field = ValueList<EffectDefinition>.From(value); } = ValueList<EffectDefinition>.From([]);

    // What a submit firing this action may carry; undeclared parts are rejected.
    public OutputMap Output { get; init; } = OutputMap.Empty;

    public SchemaRef? OutputSchema { get; init; }

    public ReviewSettings? Review { get; init; }

    // Set on a claim: taking it leases the item to the actor, and the target is a claimed state (the origin, for a self-loop).
    public LeaseSpec? Lease { get; init; }

    // A claim's view for its holder.
    public ContextSpec? Context { get; init; }

    public bool IsClaim => Lease is not null;

    // A claim that stays put takes the lease and records no transition.
    public bool IsSelfLoop => Target is TransitionTarget.State { Name: var name } && name == From;

    // Run in order before the transition commits; any failure rejects the submit.
    public IReadOnlyList<RunRef> Runs { get; init => field = ValueList<RunRef>.From(value); } = ValueList<RunRef>.From([]);

    // Run after the transition is committed; best-effort, so a failure is reported, never rolled back, and records nothing.
    public IReadOnlyList<RunRef> After { get; init => field = ValueList<RunRef>.From(value); } = ValueList<RunRef>.From([]);

    // Fired by the engine, as `system`, on an item whose lease lapsed in the claimed state this leaves.
    public bool OnExpiry { get; init; }

    // The holder keeps the lease through this action instead of releasing it.
    public bool KeepLease { get; init; }

    // The assignee survives this action instead of being cleared with the transition.
    public bool KeepAssignee { get; init; }

    // How an effect moves a target: an unconditional `system` transition into the value (a `when` needs output an effect has none of).
    public bool IsEffectInto(StateName to) =>
        Roles.Contains(WorkflowRoles.System) && When is null && Target is TransitionTarget.State { Name: var name } && name == to;

    // Fired only by the engine: the one way out of a terminal state.
    public bool IsEffectOnly => Roles.Count > 0 && Roles.All(r => r == WorkflowRoles.System);
}
