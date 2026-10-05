namespace AgentWorkflow.Infrastructure.Security;

public enum InvalidTokenReason
{
    Missing,
    Malformed,
    Expired,
    Unrecognised,
}

// The message is agent-facing and built here, never from IdentityModel text, so it cannot echo the token.
public sealed class InvalidTokenException(InvalidTokenReason reason, string message) : InvalidOperationException(message)
{
    public InvalidTokenReason Reason { get; } = reason;
}
