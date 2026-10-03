using System.Text.Json;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Tests.Mcp.Reading;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AgentWorkflow.Tests.Integration;

// How a real client reaches the server: the built executable as a child process, configured by environment, driven over stdio.
internal static class RealServer
{
    private static readonly string ServerDll = Path.Combine(AppContext.BaseDirectory, "AgentWorkflow.Mcp.dll");

    public static string Dotnet => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";

    public static Dictionary<string, string?> ChildEnvironment(LoopbackVault vault, string workflowPath, string? notesFolder = null) => new()
    {
        ["Workflows__default__Path"] = workflowPath,
        ["Obsidian__BaseAddress"] = vault.BaseAddress.ToString(),
        ["Obsidian__ApiKey"] = "test-key",
        ["Obsidian__NotesFolder"] = notesFolder ?? vault.Vault.Options.NotesFolder,
        ["Session__TokenSecret"] = TestTokens.Secret,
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
        var withToken = new Dictionary<string, object?>(args ?? []) { [TokenFilters.TokenArgumentKey] = token };
        return client.CallToolAsync(
            new CallToolRequestParams
            {
                Name = tool,
                Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(withToken)),
            },
            TestContext.Current.CancellationToken).AsTask();
    }

    public async Task<IReadOnlyList<string>> ToolNamesAsync() =>
        [.. (await client.ListToolsAsync(new ListToolsRequestParams(), TestContext.Current.CancellationToken)).Tools.Select(t => t.Name)];

    // The process belongs to the Pipeline.
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
