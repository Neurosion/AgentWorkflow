namespace AgentWorkflow.Application;

// Bound from the configuration root, so `--role dev --actor dev-1` on the command line sets them.
public sealed class SessionOptions
{
    public string? Role { get; set; }

    public string? Actor { get; set; }

    // Which registered workflow the hook (no token) checks against; `--workflow-id lean`. Unset: `default`.
    public string? WorkflowId { get; set; }
}
