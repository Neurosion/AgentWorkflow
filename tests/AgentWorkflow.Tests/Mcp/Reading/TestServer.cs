using AgentWorkflow.Application.Tools;
using AgentWorkflow.Tests.Mcp;
using System.IO.Pipelines;
using System.Text.Json;
using AgentWorkflow.Mcp;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Stores.FileSystem;
using Shouldly;
using AgentWorkflow.Tests.Security;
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

    // Writes one item straight into the server's own store (the file store under Store:File:Root), as an operator's earlier work would have.
    public Task SeedAsync(string id, string state, string type, string? parent = null, IDictionary<string, object?>? fields = null) =>
        SeedAsync(Services, id, state, type, parent, fields);

    public static async Task SeedAsync(IServiceProvider services, string id, string state, string type, string? parent = null, IDictionary<string, object?>? fields = null)
    {
        var all = new Dictionary<string, object?>(fields ?? new Dictionary<string, object?>()) { [HierarchyFields.Type] = type };
        if (parent is not null) all[HierarchyFields.Parent] = parent;
        var written = await services.GetRequiredService<EngineWorld>().Store.ShouldBeOfType<ResilientStore>().Inner.ShouldBeAssignableTo<TracedStore>()!.Inner.ShouldBeOfType<FileStateStore>().Seed(new ItemSnapshot(id, state, all, 0), TestContext.Current.CancellationToken);
        if (!written.IsOk) throw new InvalidOperationException($"Seed of {id} failed: {written.Violation!.Message}");
    }

    // Null in connection mode: the server takes identity from its credential, so calls carry no token.
    private string? Token { get; init; }

    // A fresh file store per config, the shared server fixture workflow.
    public static Dictionary<string, string?> Config(string? workflowPath = null) => new()
    {
        ["Workflows:default:Path"] = workflowPath ?? Path.Combine(TestFixtures.Dir, "server-engine.yaml"),
        ["Store:File:Root"] = Directory.CreateTempSubdirectory("aw-testserver").FullName,
        ["Session:PublicKeyPath"] = TestKeys.Primary.PublicKeyPath,
        ["CallLog:Enabled"] = "false",
    };

    public static Dictionary<string, string?> OperatorConfig(string? workflowPath = null)
    {
        var config = Config(workflowPath);
        config["Server:Profile"] = "operator";
        return config;
    }

    // Connection identity: the credential minted for one role, no token argument.
    public static Dictionary<string, string?> ConnectedConfig(string credential, string? workflowPath = null, string? profile = null)
    {
        var config = Config(workflowPath);
        config["Server:Profile"] = profile;
        config["Identity:Credential"] = credential;
        return config;
    }

    public static IHost Build(string[] args, IDictionary<string, string?>? config = null, Action<IServiceCollection>? replace = null, Pipe? input = null, Pipe? output = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(config ?? Config()).AddCommandLine(args);
        builder.AddAgentWorkflowServer().WithStreamServerTransport((input ?? new Pipe()).Reader.AsStream(), (output ?? new Pipe()).Writer.AsStream());
        replace?.Invoke(builder.Services);
        return builder.Build();
    }

    public static async Task<TestServer> StartAsync(
        string role, string actor = "actor-1", Action<IServiceCollection>? replace = null, IDictionary<string, string?>? config = null) =>
        await StartAsync(config, replace, TestTokens.Mint("default", role, actor));

    // Connection mode: the credential names the role; clock (if given) drives its expiry.
    public static Task<TestServer> StartConnectedAsync(
        string role, string actor = "actor-1", Action<IServiceCollection>? replace = null, TimeProvider? clock = null, bool operatorProfile = false) =>
        StartAsync(
            ConnectedConfig(TestTokens.Mint("default", role, actor, clock), profile: operatorProfile ? "operator" : null),
            s =>
            {
                if (clock is not null)
                {
                    s.AddSingleton(clock);
                }

                replace?.Invoke(s);
            },
            token: null);

    internal static async Task<TestServer> StartAsync(IDictionary<string, string?>? config, Action<IServiceCollection>? replace, string? token)
    {
        var ct = TestContext.Current.CancellationToken;
        Pipe toServer = new(), fromServer = new();
        var host = Build([], config, replace, toServer, fromServer);
        await host.StartAsync(ct);
        var client = await McpClient.CreateAsync(
            new StreamClientTransport(toServer.Writer.AsStream(), fromServer.Reader.AsStream()), cancellationToken: ct);
        return new TestServer(host, client) { Token = token };
    }

    // ListTools carries no token (ListToolsRequestParams has only Cursor), so it lists every registered tool.
    public async Task<IReadOnlyList<string>> ToolNamesAsync() =>
        [.. (await Client.ListToolsAsync(new ListToolsRequestParams(), TestContext.Current.CancellationToken))
            .Tools.Select(t => t.Name)];

    public Task<CallToolResult> CallAsync(string tool, Dictionary<string, object?>? args = null) =>
        ReplyHygiene.Guarded(tool, Client.CallToolAsync(
            new CallToolRequestParams { Name = tool, Arguments = ArgumentsWithToken(args, Token) },
            TestContext.Current.CancellationToken).AsTask());

    // Token rides as a normal, visible tool-call argument (key "token") — no known MCP client can inject custom
    // _meta per call (see ToolCalls), so this is what a real client actually sends.
    private static IDictionary<string, JsonElement> ArgumentsWithToken(Dictionary<string, object?>? args, string? token)
    {
        var withToken = new Dictionary<string, object?>(args ?? []);
        if (token is not null)
        {
            withToken[ToolArguments.TokenKey] = token;
        }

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
