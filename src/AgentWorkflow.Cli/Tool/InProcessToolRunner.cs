using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Application.Tools;
using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Cli.Telemetry;
using AgentWorkflow.Composition;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Cli.Tool;

// Runs tool calls inside this process through the same ToolCalls the MCP server uses, so a verb answers and refuses exactly as the matching tool does.
// The host reads the configuration the operator's MCP host entry would give the server (env vars, then --env-file).
public sealed class InProcessToolRunner : IToolRunner
{
    private readonly IHost host;

    private InProcessToolRunner(IHost host) => this.host = host;

    public static async Task<IToolRunner> StartAsync(IReadOnlyList<string> serverArgs, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var host = ToolHost.CreateBuilder([.. serverArgs]).Build();
        try
        {
            // Starting runs the same startup validation the server does.
            await host.StartAsync(ct);
            CliHostMetrics.RecordStartup(System.Diagnostics.Stopwatch.GetElapsedTime(started));
        }
        catch
        {
            host.Dispose();
            throw;
        }

        return new InProcessToolRunner(host);
    }

    public IdentityOptions Identity => host.Services.GetRequiredService<IOptions<IdentityOptions>>().Value;


    public Task<IReadOnlyList<ToolSpec>> ListAsync(CancellationToken ct)
    {
        var declaresToken = host.Services.GetRequiredService<IIdentitySource>().DeclaresToken;
        IReadOnlyList<ToolSpec> specs = [.. host.Services.GetRequiredService<ToolCatalog>().Definitions
            .Select(d => new ToolSpec(d.Name, d.Description, d.Listed(declaresToken)))];
        return Task.FromResult(specs);
    }

    public async Task<ToolReply> CallAsync(string name, JsonObject arguments, CancellationToken ct)
    {
        var values = arguments.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value));
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ToolCalls>().InvokeAsync(name, values, ct);
    }

    public async ValueTask DisposeAsync()
    {
        await host.StopAsync();
        host.Dispose();
    }
}
