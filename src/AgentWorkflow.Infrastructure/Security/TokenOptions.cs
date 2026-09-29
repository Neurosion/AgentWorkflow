namespace AgentWorkflow.Infrastructure.Security;

public sealed class TokenOptions
{
    // Same trust tier as Obsidian:ApiKey; HMAC-signs and verifies every per-call identity token.
    public string TokenSecret { get; set; } = "";
}
