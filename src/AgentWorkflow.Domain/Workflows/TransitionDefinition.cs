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

    // Run in order before the transition commits; any failure rejects the submit.
    public IReadOnlyList<RunRef> Runs { get; init => field = ValueList<RunRef>.From(value); } = ValueList<RunRef>.From([]);

    // How an effect moves a target: a declared transition into the value that the effect role fires.
    public bool IsEffectInto(StateName to) =>
        Roles.Contains(WorkflowRoles.Effect) && Target is TransitionTarget.State { Name: var name } && name == to;

    // Fired only by effects: the one way out of a terminal state.
    public bool IsEffectOnly => Roles.Count > 0 && Roles.All(r => r == WorkflowRoles.Effect);
}
