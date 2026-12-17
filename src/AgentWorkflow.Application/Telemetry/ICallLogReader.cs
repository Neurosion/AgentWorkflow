namespace AgentWorkflow.Application.Telemetry;

public interface ICallLogReader
{
    // Records at or after `since`, oldest first. Unparseable lines are skipped.
    IReadOnlyList<CallRecord> Read(DateTimeOffset since);
}
