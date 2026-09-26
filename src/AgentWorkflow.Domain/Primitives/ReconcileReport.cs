namespace AgentWorkflow.Domain.Primitives;

// Read-time annotation, never persisted. Blocking rejects every write except raise_flag and answer_decision.
public sealed record ReconcileReport(IReadOnlyList<Violation> Blocking, IReadOnlyList<Violation> Warnings)
{
    public bool IsBlocking => Blocking.Count > 0;
}
