namespace AgentWorkflow.Infrastructure.Workflows;

// Process-global parse/eval settings, shared across every workflow id. Per-id file location lives in
// WorkflowRegistryOptions instead: identity (and so which workflow id applies) is now per-call, not per-process.
public sealed class WorkflowOptions
{
    // For stages that declare no `lease`.
    public TimeSpan DefaultLeaseDuration { get; set; } = TimeSpan.FromHours(1);

    // YamlDotNet recurses per nesting level, so unbounded input can overflow the stack before any check runs.
    public int MaxDefinitionLength { get; set; } = 1024 * 1024;

    public int MaxDefinitionDepth { get; set; } = 32;

    // Effect expression operators; null = all the adapter supports. Nullable so binding replaces, not appends to, a default list.
    public string[]? ExpressionOperators { get; set; }
}
