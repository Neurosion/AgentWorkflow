namespace AgentWorkflow.Application.Telemetry;

// Best effort: a failing log must never fail a call.
public interface ICallLog
{
    void Record(CallRecord record);
}
