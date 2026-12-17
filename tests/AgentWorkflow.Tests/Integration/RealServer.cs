using AgentWorkflow.Application.Tools;
using System.Text.Json;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Tests.Security;
using AgentWorkflow.Tests.Mcp.Reading;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AgentWorkflow.Tests.Integration;

// How a real client reaches the server: the built executable as a child process, configured by environment, driven over stdio.
internal static class RealServer
{
    private static readonly string ServerDll = Path.Combine(AppContext.BaseDirectory, "AgentWorkflow.Mcp.dll");

    public static string Dotnet => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";

    // The file store under an existing folder, one workflow: the configuration a client entry would carry.
    public static Dictionary<string, string?> ChildEnvironment(string storeRoot, string workflowPath) => new()
    {
        ["Workflows__default__Path"] = workflowPath,
        ["Store__Kind"] = "file",
        ["Store__File__Root"] = storeRoot,
        ["Session__PublicKeyPath"] = TestKeys.Primary.PublicKeyPath,
    };

    public static StdioClientTransportOptions Options(IReadOnlyDictionary<string, string?> env, params string[] extraArgs) => new()
    {
        Command = Dotnet,
        Arguments = [ServerDll, .. extraArgs],
        WorkingDirectory = AppContext.BaseDirectory,
        EnvironmentVariables = new Dictionary<string, string?>(env),
    };
}

// One agent's view of a shared server process: identity is per call, so each agent only brings its own token.
internal sealed class RealSession(McpClient client, string token) : IAsyncDisposable
{
    public static async Task<McpClient> ConnectAsync(IReadOnlyDictionary<string, string?> env) =>
        await McpClient.CreateAsync(new StdioClientTransport(RealServer.Options(env)), cancellationToken: TestContext.Current.CancellationToken);

    public static RealSession For(McpClient client, string role, string actor) => new(client, TestTokens.Mint("default", role, actor));

    public Task<CallToolResult> CallAsync(string tool, Dictionary<string, object?>? args = null)
    {
        var withToken = new Dictionary<string, object?>(args ?? []) { [ToolArguments.TokenKey] = token };
        return AgentWorkflow.Tests.Mcp.ReplyHygiene.Guarded(tool, client.CallToolAsync(
            new CallToolRequestParams
            {
                Name = tool,
                Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(withToken)),
            },
            TestContext.Current.CancellationToken).AsTask());
    }

    public async Task<IReadOnlyList<string>> ToolNamesAsync() =>
        [.. (await client.ListToolsAsync(new ListToolsRequestParams(), TestContext.Current.CancellationToken)).Tools.Select(t => t.Name)];

    // The process belongs to the Pipeline.
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
