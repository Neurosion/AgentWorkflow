using System.Text.Json;

namespace AgentWorkflow.Cli;

// How one AI tool finds an MCP server, its instructions and its skills. Data (clients.json), so adding a tool is a JSON entry.
// Env: "file" = server args end with --env-file EnvFileArg (absolute path to local.env when null); the entry holds no values.
// TasksConfig: a tool with runnable tasks gets a "Workflow dashboard" task merged there (VS Code: .vscode/tasks.json).
// PermissionsConfig + Deny: a tool with a permission file gets these rules merged into permissions.deny; {keys} = the private key directory.
// ScopeHookMatcher: set = the file-scope hook is installed into PermissionsConfig under this PreToolUse matcher.
// Instructions: ImportBlock set = block written there and imported by one `@` line; null = marked block inside the file.
public sealed record ClientProfile(
    string Name,
    IReadOnlyList<string> Detect,
    string McpConfig,
    string ServersKey,
    string? Type,
    string Env,
    string? EnvFileArg,
    string Instructions,
    string? ImportBlock,
    string Skills,
    string Docs,
    string Next,
    string? TasksConfig = null,
    string? PermissionsConfig = null,
    IReadOnlyList<string>? Deny = null,
    string? ScopeHookMatcher = null)
{
    private const string Resource = "assets/clients.json";

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    public static IReadOnlyList<ClientProfile> Embedded()
    {
        using var stream = typeof(ClientProfile).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException($"missing embedded resource {Resource}");
        return JsonSerializer.Deserialize<List<ClientProfile>>(stream, Options) ?? [];
    }
}
