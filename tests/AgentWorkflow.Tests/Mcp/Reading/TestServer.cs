using System.IO.Pipelines;
using System.Text.Json;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AgentWorkflow.Tests.Mcp.Reading;

// The production composition over in-memory streams: only the transport and the store's HTTP handler differ.
internal sealed class TestServer : IAsyncDisposable
{
    private readonly IHost _host;

    private TestServer(IHost host, McpClient client)
    {
        _host = host;
        Client = client;
    }

    public McpClient Client { get; }

    public IServiceProvider Services => _host.Services;

    public static Dictionary<string, string?> Config(string notesFolder = "notes") => new()
    {
        ["Workflow:Path"] = WorkflowYaml.SamplePath,
        ["Obsidian:BaseAddress"] = "https://obsidian.test/",
        ["Obsidian:ApiKey"] = "test-key",
        ["Obsidian:NotesFolder"] = notesFolder,
    };

    public static IHost Build(string[] args, IDictionary<string, string?>? config = null, Action<IServiceCollection>? replace = null, Pipe? input = null, Pipe? output = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(config ?? Config()).AddCommandLine(args);
        builder.AddAgentWorkflowServer().WithStreamServerTransport((input ?? new Pipe()).Reader.AsStream(), (output ?? new Pipe()).Writer.AsStream());
        replace?.Invoke(builder.Services);
        return builder.Build();
    }

    public static async Task<TestServer> StartAsync(
        string role, string actor = "actor-1", Action<IServiceCollection>? replace = null, IDictionary<string, string?>? config = null)
    {
        var ct = TestContext.Current.CancellationToken;
        Pipe toServer = new(), fromServer = new();
        var host = Build(["--role", role, "--actor", actor], config, replace, toServer, fromServer);
        await host.StartAsync(ct);
        var client = await McpClient.CreateAsync(
            new StreamClientTransport(toServer.Writer.AsStream(), fromServer.Reader.AsStream()), cancellationToken: ct);
        return new TestServer(host, client);
    }

    public async Task<IReadOnlyList<string>> ToolNamesAsync() =>
        [.. (await Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).Select(t => t.Name)];

    public Task<CallToolResult> CallAsync(string tool, Dictionary<string, object?>? args = null) =>
        Client.CallToolAsync(tool, args ?? [], cancellationToken: TestContext.Current.CancellationToken).AsTask();

    public static JsonElement Json(CallToolResult result) =>
        JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text).RootElement;

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await _host.StopAsync(CancellationToken.None);
        _host.Dispose();
    }
}
