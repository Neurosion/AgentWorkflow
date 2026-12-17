namespace AgentWorkflow.Application.Security;

// Throws on missing/malformed/unverifiable tokens, matching ScopedWorkflowRuntime/ScopedActorContext's throw style.
public interface ITokenValidator
{
    TokenClaims Validate(string? token);
}
