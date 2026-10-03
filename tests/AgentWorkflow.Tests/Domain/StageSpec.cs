using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Tests.Domain;

// Test shorthand for a state owned by one role; `Stages.Expand` writes out the claim, ask and output a workflow author would declare.
internal sealed record StageSpec(
    StateName State,
    RoleName Role,
    TimeSpan LeaseDuration,
    IReadOnlyList<SectionName> Projection,
    IReadOnlyList<SectionName> ParentProjection,
    IReadOnlyList<StateName> ParentStates,
    SchemaRef? OutputSchema,
    OutputMap Output,
    ReviewSettings? Review = null)
{
    public static StageSpec Of(StateName state, RoleName role, OutputMap? output = null, ReviewSettings? review = null, IReadOnlyList<StateName>? parentStates = null) =>
        new(state, role, TimeSpan.FromHours(1), [], [], parentStates ?? [], null, output ?? OutputMap.Empty, review);
}

internal static class Stages
{
    // Adds one stage to an existing type, as the loaded workflow would carry it.
    public static ItemTypeDefinition AddStage(this ItemTypeDefinition type, StageSpec stage, StateName? park = null) =>
        type with { Transitions = Expand(type.Transitions, [stage], park) };

    // Swaps a type's stages for these, keeping its other actions.
    public static ItemTypeDefinition ReplaceStages(this ItemTypeDefinition type, StateName? park, params StageSpec[] stages) =>
        type with { Transitions = Expand(type.Transitions.Where(t => !t.IsClaim && t.Trigger != WorkflowTriggers.Ask), stages, park) };

    // The stage owns its state's output for its role; every other action out of the state takes none.
    // A stage with a park gets an ask into it, and a claim that stays put.
    public static IReadOnlyList<TransitionDefinition> Expand(IEnumerable<TransitionDefinition> declared, IReadOnlyList<StageSpec> stages, StateName? park = null)
    {
        IEnumerable<TransitionDefinition> asks = park is { } p ? stages.Select(s => Ask(s, p)) : [];
        return [.. declared.Select(t => WithOutput(t, stages)), .. asks, .. stages.Select(Claim)];
    }

    private static TransitionDefinition WithOutput(TransitionDefinition transition, IReadOnlyList<StageSpec> stages) =>
        stages.FirstOrDefault(s => s.State == transition.From && transition.Roles.Contains(s.Role)) is { } stage
            ? transition with { Output = stage.Output, OutputSchema = stage.OutputSchema, Review = stage.Review }
            : transition;

    private static TransitionDefinition Claim(StageSpec stage) =>
        new(stage.State, new TransitionTarget.State(stage.State), WorkflowTriggers.Claim, [stage.Role], null,
            stage.ParentStates.Count > 0 ? [new GuardRef(ParentInGuard.GuardName, [.. stage.ParentStates.Select(s => s.Value)])] : [])
        {
            Lease = new LeaseSpec(stage.LeaseDuration),
            Context = new ContextSpec(stage.Projection, stage.ParentProjection),
        };

    private static TransitionDefinition Ask(StageSpec stage, StateName park) =>
        new(stage.State, new TransitionTarget.State(park), WorkflowTriggers.Ask, [stage.Role], null, []);
}
