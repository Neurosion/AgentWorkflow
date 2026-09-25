using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

public sealed record GuardContext(
    WorkflowDefinition Definition,
    WorkItem Item,
    Actor Actor,
    TransitionDefinition Transition,
    StageOutput Output,
    DateTimeOffset Now);
