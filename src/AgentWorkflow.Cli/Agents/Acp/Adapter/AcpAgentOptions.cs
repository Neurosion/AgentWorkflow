namespace AgentWorkflow.Cli.Agents.Acp.Adapter;

// Command and Args start the ACP agent. Neither may carry the credential: it travels in the process environment
// and the MCP server entry sent over the protocol.
public sealed record AcpAgentOptions(string Command, IReadOnlyList<string> Args)
{
    // Where finished turns' text is written (credential redacted). Null: no transcript is kept.
    public string? TranscriptDirectory { get; init; }

    // How long a cancelled turn gets to answer before the process is killed.
    public TimeSpan CancelGrace { get; init; } = TimeSpan.FromSeconds(10);

    public int MaxOutput { get; init; } = 1_000_000;
}
