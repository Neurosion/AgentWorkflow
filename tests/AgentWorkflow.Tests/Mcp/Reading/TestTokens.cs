using AgentWorkflow.Application.Security;
using AgentWorkflow.Tests.Security;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Tests.Mcp.Reading;

// Mints an ES256 token TestServer.Config's Session:PublicKeyPath verifies.
internal static class TestTokens
{
    public static string Mint(string workflowId, string? role, string? actor, TimeProvider? clock = null, TimeSpan? lifetime = null) =>
        SignedTokenMinter.Ecdsa(
            Options.Create(new TokenOptions { PrivateKeyPath = TestKeys.Primary.PrivateKeyPath, Lifetime = lifetime ?? TimeSpan.FromHours(1) }),
            clock ?? TimeProvider.System).Mint(new TokenClaims(workflowId, role, actor));
}
