using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AgentWorkflow.Tests.Mcp.Reading;

// Mints a token HmacTokenValidator can verify: same claim names, same HMAC secret as TestServer.Config's Session:TokenSecret.
internal static class TestTokens
{
    internal const string Secret = "test-only-token-secret-not-for-production-use-32+chars";

    private static readonly JsonWebTokenHandler Handler = new();

    public static string Mint(string workflowId, string? role, string? actor)
    {
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Secret)), SecurityAlgorithms.HmacSha256);
        var claims = new Dictionary<string, object> { ["workflowId"] = workflowId };
        if (role is not null)
        {
            claims["role"] = role;
        }

        if (actor is not null)
        {
            claims["actor"] = actor;
        }

        return Handler.CreateToken(new SecurityTokenDescriptor { Claims = claims, SigningCredentials = credentials });
    }
}
