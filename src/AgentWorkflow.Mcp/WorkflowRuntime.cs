using AgentWorkflow.Application;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Mcp;

// The definition is configuration, loaded once before the host is built; workflow state stays in the store.
public sealed record WorkflowRuntime(WorkflowDefinition Definition, WorkflowPolicy Policy) : IWorkflowRuntime;
