namespace AgentWorkflow.Cli.Agents.Sessions;

// Owns the per-agent temp directory holding the MCP config (which carries the credential). The text forms never
// show the credential; Discard (after server init) or Dispose deletes the directory. A delete another process blocks
// (an open handle on Windows) blanks the credential and is retried until the directory is gone or the session is disposed.
public sealed class AgentSession : IDisposable
{
    internal static readonly TimeSpan RetryPeriod = TimeSpan.FromMilliseconds(100);

    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private ITimer? _retry;
    private bool _discarded;

    internal AgentSession(
        string directory,
        string mcpConfigPath,
        string settingsPath,
        IReadOnlyDictionary<string, string> childEnvironment,
        IReadOnlyList<string> denyRules,
        TimeProvider time)
    {
        _time = time;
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

            if (SessionFiles.TryDeleteDirectory(Directory))
            {
                _discarded = true;
                return;
            }

            _retry ??= _time.CreateTimer(_ => Retry(), null, RetryPeriod, RetryPeriod);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_discarded)
            {
                return;
            }

            _discarded = true;
            _retry?.Dispose();
            _retry = null;
            SessionFiles.TryDeleteDirectory(Directory);
        }
    }

    private void Retry()
    {
        lock (_gate)
        {
            if (_discarded || !SessionFiles.TryDeleteDirectory(Directory))
            {
                return;
            }

            _discarded = true;
            _retry?.Dispose();
            _retry = null;
        }
    }

    public override string ToString() => $"AgentSession {{ Directory = {Directory} }}";
}

internal static class SessionFiles
{
    // True when the directory no longer exists.
    public static bool TryDeleteDirectory(string directory)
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

        return !System.IO.Directory.Exists(directory);
    }
}
