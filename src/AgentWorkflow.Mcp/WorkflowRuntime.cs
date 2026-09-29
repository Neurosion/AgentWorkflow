using AgentWorkflow.Application;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Mcp;

// Definition is parsed fresh per call scope (RequestContextProvider); workflow state stays in the store.
public sealed record WorkflowRuntime(WorkflowDefinition Definition, WorkflowPolicy Policy) : IWorkflowRuntime;
