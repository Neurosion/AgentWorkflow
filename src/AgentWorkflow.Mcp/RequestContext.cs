namespace AgentWorkflow.Mcp;

// One per MCP call (DI-scoped). Providers each read only the slice they need.
public sealed record RequestContext(string WorkflowId, string? Role, string? Actor);
