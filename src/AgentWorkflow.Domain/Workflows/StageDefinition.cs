using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

public sealed record StageDefinition(
    StateName State,
    RoleName Role,
    TimeSpan LeaseDuration,
    IReadOnlyList<SectionName> Projection,
    SchemaRef? OutputSchema,
    OutputMap Output,
    TaskSettings? Tasks = null)
{
    // Derived so a task unit without task settings is unrepresentable.
    public WorkUnit Unit => Tasks is null ? WorkUnit.Item : WorkUnit.Task;
}
