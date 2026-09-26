using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Infrastructure.Workflows;

// Guards resolve against the stage schemas compiled with this definition, so the two travel together.
public sealed record LoadedWorkflow(WorkflowDefinition Definition, IGuardResolver Guards);
