using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgentWorkflow.Mcp.Cli;

// `hook pre-tool-use --role r --actor a`: one check per process, no MCP transport.
public static class HookCommand
{
    public static bool Matches(IReadOnlyList<string> args) => args is ["hook", "pre-tool-use", ..];

    public static string[] Options(string[] args) => Matches(args) ? args[2..] : args;

    // Startup (definition, role, options) runs inside the same fail-closed net as the check itself.
    public static async Task<int> RunAsync(Func<IHost> build, TextReader stdin, TextWriter stderr, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(stderr);
        try
        {
            using var host = build();
            await host.StartAsync(ct);
            try
            {
                using var scope = host.Services.CreateScope();
                return await scope.ServiceProvider.GetRequiredService<PreToolUseHook>().RunAsync(stdin, stderr, ct);
            }
            finally
            {
                await host.StopAsync(CancellationToken.None);
            }
        }
        catch (Exception e)
        {
            await stderr.WriteLineAsync($"File scope blocked the edit (fail closed): {e.Message}");
            return PreToolUseHook.Block;
        }
    }
}
