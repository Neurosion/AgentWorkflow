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

    private string Token { get; init; } = "";

    public static Dictionary<string, string?> Config(string notesFolder = "notes") => new()
    {
        ["Workflows:default:Path"] = WorkflowYaml.SamplePath,
        ["Obsidian:BaseAddress"] = "https://obsidian.test/",
        ["Obsidian:ApiKey"] = "test-key",
        ["Obsidian:NotesFolder"] = notesFolder,
        ["Session:TokenSecret"] = TestTokens.Secret,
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
        var host = Build([], config, replace, toServer, fromServer);
        await host.StartAsync(ct);
        var client = await McpClient.CreateAsync(
            new StreamClientTransport(toServer.Writer.AsStream(), fromServer.Reader.AsStream()), cancellationToken: ct);
        return new TestServer(host, client) { Token = TestTokens.Mint("default", role, actor) };
    }

    // ListTools carries no per-call argument channel (ListToolsRequestParams has only Cursor) — this exercises
    // the fail-closed path (no token decoded -> ToolAccess.Listed returns an empty list), same as a real client's
    // ListTools call, which can't attach a token under this carriage mechanism either (protocol-level limitation).
    public async Task<IReadOnlyList<string>> ToolNamesAsync() =>
        [.. (await Client.ListToolsAsync(new ListToolsRequestParams(), TestContext.Current.CancellationToken))
            .Tools.Select(t => t.Name)];

    public Task<CallToolResult> CallAsync(string tool, Dictionary<string, object?>? args = null) =>
        Client.CallToolAsync(
            new CallToolRequestParams { Name = tool, Arguments = ArgumentsWithToken(args, Token) },
            TestContext.Current.CancellationToken).AsTask();

    // Token rides as a normal, visible tool-call argument (key "token") — no known MCP client can inject custom
    // _meta per call (see TokenFilters.cs), so this is what a real client actually sends.
    private static IDictionary<string, JsonElement> ArgumentsWithToken(Dictionary<string, object?>? args, string token)
    {
        var withToken = new Dictionary<string, object?>(args ?? []) { [TokenFilters.TokenArgumentKey] = token };
        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(withToken))!;
    }

    public static JsonElement Json(CallToolResult result) =>
        JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text).RootElement;

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await _host.StopAsync(CancellationToken.None);
        _host.Dispose();
    }
}
