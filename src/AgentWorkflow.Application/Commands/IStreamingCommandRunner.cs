namespace AgentWorkflow.Application.Commands;

public enum StreamKind
{
    Output,
    Error,
}

public sealed record ProcessLine(StreamKind Stream, string Text);

// TimedOut: killed at the invocation deadline. Cancelled: killed because the caller's token fired.
// A start failure is ExitCode -1 with StartError set and no lines.
public sealed record StreamedExit(int ExitCode, bool TimedOut, bool Cancelled, string? StartError = null);

// A running child. Lines arrive as the child writes them (stdout and stderr interleaved by arrival), each cut to
// the invocation's MaxOutput characters. The sequence ends once both streams are closed.
public interface IStreamingProcess : IAsyncDisposable
{
    IAsyncEnumerable<ProcessLine> Lines { get; }

    Task WriteLineAsync(string text, CancellationToken ct);

    void CloseInput();

    Task<StreamedExit> Completion { get; }
}

// Same allowlist rules as ICommandRunner (argument list, no shell, allowlisted env), but the caller reads output
// live and writes stdin. The child's whole process tree dies on cancel, on the deadline, on dispose, and when
// this process exits.
public interface IStreamingCommandRunner
{
    IStreamingProcess Start(CommandInvocation invocation, CancellationToken ct);
}
