using System.Text;
using AgentWorkflow.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AgentWorkflow.Mcp.Composition;

// Infrastructure (TokenOptions, JWT signing) stays behind this composition-root boundary; Cli/MintTokenCommand
// only ever sees an IHost and calls Mint, keeping Mcp's Cli/ free of a direct Infrastructure reference
// (see tests/AgentWorkflow.Tests/Architecture/CompositionRootTests.cs).
public static class MintTokenHost
{
    private static readonly JsonWebTokenHandler Handler = new();

    // Deliberately not AddAgentWorkflowServer: minting a token needs only the shared secret, not a valid
    // workflow registry, Obsidian settings, etc. --workflow/--role/--actor read straight off IConfiguration.
    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Services.AddOptions<TokenOptions>().Bind(builder.Configuration.GetSection(ServerComposition.SessionSection)).ValidateTokenOnStart();
        return builder;
    }

    public static string Mint(IHost host, string workflowId, string? role, string? actor)
    {
        var options = host.Services.GetRequiredService<IOptions<TokenOptions>>().Value;
        var secret = options.TokenSecret;
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)), SecurityAlgorithms.HmacSha256);
        var claims = new Dictionary<string, object> { ["workflowId"] = workflowId };
        if (role is not null)
        {
            claims["role"] = role;
        }

        if (actor is not null)
        {
            claims["actor"] = actor;
        }

        return Handler.CreateToken(new SecurityTokenDescriptor { Claims = claims, SigningCredentials = credentials, Expires = DateTime.UtcNow + options.Lifetime });
    }
}
