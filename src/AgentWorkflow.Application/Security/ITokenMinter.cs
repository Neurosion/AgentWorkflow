namespace AgentWorkflow.Application.Security;

// Signs claims into a token that expires at claims.Expires when set, else after TokenOptions.Lifetime. Minters only (mint-token, aw mint, aw run); an agent server never holds one.
public interface ITokenMinter
{
    string Mint(TokenClaims claims);
}
