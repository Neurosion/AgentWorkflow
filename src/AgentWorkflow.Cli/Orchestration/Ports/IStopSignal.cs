namespace AgentWorkflow.Cli.Orchestration.Ports;

public interface IStopSignal
{
    bool Requested { get; }
}

// Operator-visible lines: refusals, skipped candidates, escalations. Optional.
public interface IRunReport
{
    void Report(string message);
}
