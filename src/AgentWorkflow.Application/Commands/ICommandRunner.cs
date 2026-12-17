namespace AgentWorkflow.Application.Commands;

public sealed record CommandInvocation(
    string Executable, IReadOnlyList<string> Args, string? WorkingDirectory, TimeSpan Timeout, int MaxOutput, IReadOnlyList<EnvVar> Env);

// Output = stdout then stderr, cut to the last MaxOutput characters. TimedOut: killed at the deadline.
public sealed record CommandResult(int ExitCode, string Output, bool TimedOut);

public interface ICommandRunner
{
    bool Exists(string path);

    Task<CommandResult> RunAsync(CommandInvocation invocation, CancellationToken ct);
}
