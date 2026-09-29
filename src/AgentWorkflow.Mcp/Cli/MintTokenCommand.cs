using AgentWorkflow.Mcp.Composition;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgentWorkflow.Mcp.Cli;

// `mint-token --workflow id --role r --actor a`: one persona, one token, minted once at setup time (not
// re-issued per call - see HmacTokenValidator). Prints the token to stdout so it can be pasted into whatever
// carries the agent's per-call tool arguments (e.g. its own instructions file).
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
