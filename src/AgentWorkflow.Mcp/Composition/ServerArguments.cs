namespace AgentWorkflow.Mcp.Composition;

// The server takes only configuration: `--key value`, `/key value`, `--key=value`, `key=value`. A bare word that is no option's value is
// a command meant for `aw` (AgentWorkflow.Cli); the host would ignore it and start silently.
public static class ServerArguments
{
    public static string? MisplacedCommand(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.Contains('=')) continue;
            if (arg.StartsWith('-') || arg.StartsWith('/'))
            {
                if (i + 1 < args.Count && !args[i + 1].StartsWith('-') && !args[i + 1].StartsWith('/')) i++;
                continue;
            }

            return arg;
        }

        return null;
    }

    public static string Message(string command, IReadOnlyList<string> args) =>
        $"'{command}' is a command of the AgentWorkflow.Cli package (`aw {command}`), not of this server. "
        + $"Run it as `dotnet dnx AgentWorkflow.Cli -- {string.Join(' ', args)}` or install the tool: `dotnet tool install -g AgentWorkflow.Cli`.";
}
