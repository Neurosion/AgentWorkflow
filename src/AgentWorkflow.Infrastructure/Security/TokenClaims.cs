namespace AgentWorkflow.Infrastructure.Security;

// The 3 claims a per-call identity token carries; Mcp maps this onto its own RequestContext.
public sealed record TokenClaims(string WorkflowId, string? Role, string? Actor);
