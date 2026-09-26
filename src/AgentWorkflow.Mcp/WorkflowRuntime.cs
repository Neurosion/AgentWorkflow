using AgentWorkflow.Application;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Mcp;

// The definition is configuration, loaded once at startup; workflow state stays in the store.
public sealed class WorkflowRuntime : IWorkflowRuntime
{
    private (WorkflowDefinition Definition, WorkflowPolicy Policy)? _loaded;

    public WorkflowDefinition Definition => Loaded.Definition;

    public WorkflowPolicy Policy => Loaded.Policy;

    private (WorkflowDefinition Definition, WorkflowPolicy Policy) Loaded =>
        _loaded ?? throw new InvalidOperationException("The workflow definition has not been loaded.");

    public void Load(WorkflowDefinition definition, WorkflowPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(policy);
        if (_loaded is not null)
        {
            throw new InvalidOperationException("The workflow definition is already loaded.");
        }

        _loaded = (definition, policy);
    }
}
