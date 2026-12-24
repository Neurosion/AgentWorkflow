using System.Text.Json;
using AgentWorkflow.Cli.Orchestration.Ports;

namespace AgentWorkflow.Cli.Agents.Sessions;

// Builds what one agent may see: its own credential, an allowlisted environment, a server config and key-dir deny
// rules. The parent environment is read only through getEnv, only for allowlisted names.
public sealed class AgentSessionFactory(AgentSessionOptions options, Func<string, string?> getEnv, TimeProvider? time = null)
{
    public const string ServerName = "agentworkflow";
    public const string CredentialVariable = "Identity__Credential";

    // Signing material and any other agent's identity: never allowlisted, never configured. The vault key is named in both its old
    // top-level form (an env file not yet migrated) and the store-section form `aw setup` writes.
    private static readonly string[] ForbiddenPrefixes = ["Session__Private", "Identity__", "Obsidian__ApiKey", "Store__Obsidian__ApiKey"];

    public Outcome<AgentSession> Create(AgentLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        var forbidden = options.EnvAllowlist.Concat(options.ServerEnv.Keys).Where(IsForbidden).ToList();
        if (forbidden.Count > 0)
        {
            return Fail($"Environment names refused (signing key, identity or vault key): {string.Join(", ", forbidden)}.", launch.Item);
        }

        var directory = Path.Combine(options.TempRoot ?? Path.GetTempPath(), "aw-agent-" + Guid.NewGuid().ToString("N"));
        try
        {
            CreateUserOnlyDirectory(directory);

            var child = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var name in options.EnvAllowlist)
            {
                if (getEnv(name) is { } value)
                {
                    child[name] = value;
                }
            }

            child[CredentialVariable] = launch.Credential;
            // Set after the allowlist so a parent value never leaks through; the installed file-scope guard reads both.
            child[ScopeHook.RoleVariable] = launch.Role;
            child[ScopeHook.ActorVariable] = launch.Actor;

            var serverEnv = new Dictionary<string, string>(options.ServerEnv) { [CredentialVariable] = launch.Credential };
            // The server verifies the delegated chain against the root public key from its own settings; no per-agent key is passed.
            var serverArgs = options.ServerArgs;

            var denyRules = options.KeyDirectories.SelectMany(d => new[] { $"Read({Normalise(d)}/**)", $"Edit({Normalise(d)}/**)" }).ToList();

            var mcpConfig = Path.Combine(directory, "mcp.json");
            var settings = Path.Combine(directory, "settings.json");
            WriteUserOnly(mcpConfig, JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    [ServerName] = new { command = options.ServerCommand, args = serverArgs, env = serverEnv },
                },
            }));
            WriteUserOnly(settings, JsonSerializer.Serialize(new { permissions = new { deny = denyRules } }));

            return Outcome.Ok(new AgentSession(directory, mcpConfig, settings, child, denyRules, time ?? TimeProvider.System));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            SessionFiles.TryDeleteDirectory(directory);
            return Fail($"Agent session could not be created ({ex.GetType().Name}).", launch.Item);
        }
    }

    private static bool IsForbidden(string name) =>
        ForbiddenPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    // Claude Code reads a single leading slash as relative to the settings file; "//" anchors at the filesystem root.
    private static string Normalise(string path)
    {
        var normal = path.Replace('\\', '/').TrimEnd('/');
        return normal.StartsWith('/') && !normal.StartsWith("//", StringComparison.Ordinal) ? "/" + normal : normal;
    }

    private static Outcome<AgentSession> Fail(string message, string item) =>
        Outcome.Fail<AgentSession>(new Violation(ViolationCode.Rejected, message, item));

    private static void CreateUserOnlyDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            // Per-user temp directories inherit a user-only ACL.
            Directory.CreateDirectory(directory);
        }
        else
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void WriteUserOnly(string path, string content)
    {
        var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var writer = new StreamWriter(path, fileOptions);
        writer.Write(content);
    }
}
