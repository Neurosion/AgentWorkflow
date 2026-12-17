namespace AgentWorkflow.Application.Security;

public sealed class TokenOptions
{
    // ES256: PEM public key (SubjectPublicKeyInfo). All a server needs: it can verify a token but not mint one.
    public string PublicKeyPath { get; set; } = "";

    // ES256: PEM private key (PKCS#8). Minters only (mint-token, aw mint, aw run); never given to an agent.
    public string PrivateKeyPath { get; set; } = "";

    // Where PublicKeyPath was read from (command line, env file path or env var name; never the key). Get-only so configuration cannot bind it; the host names it via NameKeySource.
    public string PublicKeySource => _publicKeySource;

    private string _publicKeySource = "";

    public void NameKeySource(string source) => _publicKeySource = source;

    // How long a minted token stays valid; an orchestrator hands the token to an agent for a working session, so a day outlasts one.
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromDays(1);
}
