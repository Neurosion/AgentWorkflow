namespace AgentWorkflow.Application;

// One per MCP call (DI-scoped). Providers each read only the slice they need.
public sealed record RequestContext(string WorkflowId, string? Role, string? Actor, string? Item = null);
