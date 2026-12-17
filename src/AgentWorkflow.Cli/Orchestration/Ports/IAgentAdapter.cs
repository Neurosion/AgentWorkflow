using AgentWorkflow.Cli.Orchestration.Policy;

namespace AgentWorkflow.Cli.Orchestration.Ports;

public sealed record AgentLimits(TimeSpan? WallClock, int? MaxTurns, long? MaxTokens);

// Credential is in memory only: adapters hand it to the child and never persist or log it.
public sealed record AgentLaunch(string Item, string Role, string Actor, string Credential, string Prompt, AgentLimits Limits, string WorkDir, string ItemType = "", string State = "")
{
    public override string ToString() => $"AgentLaunch {{ Item = {Item}, Role = {Role}, Actor = {Actor} }}";
}

// Null usage means unknown, never zero.
public sealed record AgentProgress(long? Tokens, int? Turns);

public interface IAgentAdapter
{
    string Kind { get; }

    // Cancellation means stop: the adapter kills the agent and returns ExitKind.Stopped.
    Task<AgentExit> RunAsync(AgentLaunch launch, IProgress<AgentProgress> progress, CancellationToken ct);
}
