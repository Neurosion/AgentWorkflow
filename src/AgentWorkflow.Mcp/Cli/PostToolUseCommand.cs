namespace AgentWorkflow.Mcp.Cli;

// `hook post-tool-use [--threshold n] [--state-dir path]`: repeated-Bash-command nudge. Needs no host, vault or identity.
public static class PostToolUseCommand
{
    public static bool Matches(IReadOnlyList<string> args) => args is ["hook", "post-tool-use", ..];

    public static async Task<int> RunAsync(IReadOnlyList<string> args, TextReader stdin, TextWriter stderr, CancellationToken ct)
    {
        var threshold = RepeatedCommandHook.DefaultThreshold;
        var stateDir = RepeatedCommandHook.DefaultStateDir;
        for (var i = 2; i + 1 < args.Count; i += 2)
        {
            switch (args[i])
            {
                case "--threshold" when int.TryParse(args[i + 1], out var n) && n > 1:
                    threshold = n;
                    break;
                case "--state-dir":
                    stateDir = args[i + 1];
                    break;
            }
        }

        return await new RepeatedCommandHook(stateDir, threshold).RunAsync(stdin, stderr, ct);
    }
}
