using System.Text.Json;
using AgentWorkflow.Mcp.Composition;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgentWorkflow.Mcp.Cli;

// `mint-token --workflow id --role r --actor a`: one persona, one token, minted once at setup time (not
// re-issued per call - see HmacTokenValidator). Prints the token to stdout so it can be pasted into whatever
// carries the agent's per-call tool arguments (e.g. its own instructions file).
// `--roles a,b,c` mints one token per role and prints a JSON object role -> token, so an orchestrator can hand each
// subagent only its own; each token's actor is `<actor>-<role>` (or the role when no actor is given), so leases
// never collide across roles. Any role may be minted: the CLI needs the shared secret, which an agent must never hold.
public static class MintTokenCommand
{
    public static bool Matches(IReadOnlyList<string> args) => args is ["mint-token", ..];

    public static string[] Options(string[] args) => Matches(args) ? args[1..] : args;

    public static Task<int> RunAsync(Func<IHost> build, TextWriter stdout, TextWriter stderr)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        try
        {
            using var host = build();
            var config = host.Services.GetRequiredService<IConfiguration>();
            var workflowId = config["workflow"];
            var role = config["role"];
            var actor = config["actor"];
            if (string.IsNullOrWhiteSpace(workflowId))
            {
                stderr.WriteLine("mint-token requires --workflow <id>.");
                return Task.FromResult(1);
            }

            if (config["roles"] is { Length: > 0 } roles)
            {
                var minted = roles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct()
                    .ToDictionary(r => r, r => MintTokenHost.Mint(host, workflowId, r, actor is null ? r : $"{actor}-{r}"));
                stdout.WriteLine(JsonSerializer.Serialize(minted));
                return Task.FromResult(0);
            }

            stdout.WriteLine(MintTokenHost.Mint(host, workflowId, role, actor));
            return Task.FromResult(0);
        }
        catch (Exception e)
        {
            stderr.WriteLine($"mint-token failed: {e.Message}");
            return Task.FromResult(1);
        }
    }
}
