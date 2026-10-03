namespace AgentWorkflow.Infrastructure.Security;

public sealed class TokenOptions
{
    // Same trust tier as Obsidian:ApiKey; HMAC-signs and verifies every per-call identity token.
    public string TokenSecret { get; set; } = "";

    // How long a minted token stays valid; an orchestrator hands the token to an agent for a working session, so a day outlasts one.
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromDays(1);
}
