namespace AgentWorkflow.Cli.Agents.Sessions;

// Owns the per-agent temp directory holding the MCP config (which carries the credential). The text forms never
// show the credential; Discard (after server init) or Dispose deletes the directory.
public sealed class AgentSession : IDisposable
{
    private readonly object _gate = new();
    private bool _discarded;

    internal AgentSession(
        string directory,
        string mcpConfigPath,
        string settingsPath,
        IReadOnlyDictionary<string, string> childEnvironment,
        IReadOnlyList<string> denyRules)
    {
        Directory = directory;
        McpConfigPath = mcpConfigPath;
        SettingsPath = settingsPath;
        ChildEnvironment = childEnvironment;
        DenyRules = denyRules;
    }

    public string Directory { get; }

    public string McpConfigPath { get; }

    public string SettingsPath { get; }

    // The complete environment of the agent process: allowlisted names plus its own credential.
    public IReadOnlyDictionary<string, string> ChildEnvironment { get; }

    public IReadOnlyList<string> DenyRules { get; }

    public void Discard()
    {
        lock (_gate)
        {
            if (_discarded)
            {
                return;
            }

            _discarded = true;
            SessionFiles.DeleteDirectory(Directory);
        }
    }

    public void Dispose() => Discard();

    public override string ToString() => $"AgentSession {{ Directory = {Directory} }}";
}

internal static class SessionFiles
{
    public static void DeleteDirectory(string directory)
    {
        try
        {
            System.IO.Directory.Delete(directory, true);
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Locked file: blank what holds the credential rather than leave it readable.
            foreach (var file in System.IO.Directory.Exists(directory) ? System.IO.Directory.EnumerateFiles(directory) : [])
            {
                try
                {
                    File.WriteAllText(file, string.Empty);
                }
                catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }
}
