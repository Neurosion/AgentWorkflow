using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Triggers with built-in meaning; every other trigger name comes from the definition.
public static class WorkflowTriggers
{
    public static readonly TriggerName Ask = new("ask");
    public static readonly TriggerName Answer = new("answer");
    public static readonly TriggerName Claim = new("claim");
}
