using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application;

public interface IWorkflowRuntime
{
    WorkflowDefinition Definition { get; }

    WorkflowPolicy Policy { get; }
}
