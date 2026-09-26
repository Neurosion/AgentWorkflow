using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

public sealed record GuardContext(
    WorkflowDefinition Definition,
    ItemContext Context,
    Actor Actor,
    TransitionDefinition Transition,
    StageOutput Output,
    DateTimeOffset Now)
{
    public WorkItem Item => Context.Item;
}
