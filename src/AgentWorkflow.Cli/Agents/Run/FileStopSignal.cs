using AgentWorkflow.Cli.Orchestration.Ports;

namespace AgentWorkflow.Cli.Agents.Run;

// The operator creates the file named by Run:Stop:File to stop the run. Read-only: the launcher never creates or
// deletes it. No configured file means no stop request.
public sealed class FileStopSignal(string? path) : IStopSignal
{
    public bool Requested => !string.IsNullOrWhiteSpace(path) && File.Exists(path);
}
