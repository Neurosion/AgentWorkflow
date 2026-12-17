namespace AgentWorkflow.Cli.Agents.Sessions;

// ServerEnv: explicit settings for the agent's own MCP server (never the signing key). EnvAllowlist: parent
// variables the agent process may inherit. KeyDirectories: paths the agent host is told never to read or edit.
public sealed record AgentSessionOptions(
    string ServerCommand,
    IReadOnlyList<string> ServerArgs,
    IReadOnlyDictionary<string, string> ServerEnv,
    IReadOnlyCollection<string> EnvAllowlist,
    IReadOnlyCollection<string> KeyDirectories,
    string? TempRoot = null);
