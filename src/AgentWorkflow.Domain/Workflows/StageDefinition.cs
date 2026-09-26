using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// The stage state is its type's claim entry state.
public sealed record StageDefinition(
    StateName State,
    RoleName Role,
    TimeSpan LeaseDuration,
    IReadOnlyList<SectionName> Projection,
    IReadOnlyList<SectionName> ParentProjection,
    IReadOnlyList<StateName> ParentStates,
    SchemaRef? OutputSchema,
    OutputMap Output,
    ReviewSettings? Review = null);
