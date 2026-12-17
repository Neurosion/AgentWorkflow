namespace AgentWorkflow.Application.Security;

// The claims an identity token carries; IdentityClaims maps this onto RequestContext. Item is carried, not yet enforced.
// Expires is the token's exp (the lease end); set by validators, ignored by minters (they apply TokenOptions.Lifetime).
public sealed record TokenClaims(string WorkflowId, string? Role, string? Actor, string? Item = null, DateTimeOffset? Expires = null);
