namespace AgentWorkflow.Cli.Agents.Cli;

// Command + Args are the operator's launch prefix (for example the executable and any host flags such as
// --permission-mode); the adapter appends the flags that bind the agent to its own session. TranscriptDirectory
// null means no transcript is kept. MaxLineLength cuts one stream-json line; a cut line is counted as malformed.
public sealed record CliAgentOptions(
    string Command,
    IReadOnlyList<string> Args,
    string? TranscriptDirectory = null,
    int MaxLineLength = 4_000_000);
