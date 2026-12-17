namespace AgentWorkflow.Application.Hooks;

// Keep the client's hook timeout above this, so the verb, not the harness, decides the block.
public sealed class HookOptions
{
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);
}
