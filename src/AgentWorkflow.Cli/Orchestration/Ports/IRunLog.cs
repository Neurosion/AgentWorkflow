using AgentWorkflow.Cli.Orchestration.Policy;

namespace AgentWorkflow.Cli.Orchestration.Ports;

// Never carries the credential.
public sealed record RunRecord(
    string Item,
    string Role,
    string Agent,
    string Actor,
    int AttemptNumber,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    Attempt Outcome,
    AgentExit Exit,
    string ItemType = "",
    string State = "");

public interface IRunLog
{
    // A write failure is returned, not thrown: the run continues and reports it. Null = written.
    Task<Violation?> AppendAsync(RunRecord record, CancellationToken ct);

    // Read only when Run:ResumeCounters is on. Failure = counters start at zero.
    Task<Outcome<IReadOnlyDictionary<string, int>>> ReadAttemptsAsync(CancellationToken ct);
}
