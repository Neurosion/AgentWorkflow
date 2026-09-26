namespace AgentWorkflow.Domain.Primitives;

// Read-time annotation, never persisted. Blocking rejects every write except raise_flag and answer_decision.
public sealed record ReconcileReport
{
    public ReconcileReport(IEnumerable<Violation> blocking, IEnumerable<Violation> warnings)
    {
        Blocking = ValueList<Violation>.From(blocking);
        Warnings = ValueList<Violation>.From(warnings);
    }

    public IReadOnlyList<Violation> Blocking { get; }

    public IReadOnlyList<Violation> Warnings { get; }

    public bool IsBlocking => Blocking.Count > 0;
}
