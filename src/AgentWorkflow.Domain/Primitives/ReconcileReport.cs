namespace AgentWorkflow.Domain.Primitives;

// Read-time annotation, never persisted: the store adapter's (e.g. legacy layout) and reconcile's own.
// Blocking rejects every write except raise_flag and answer_decision.
public sealed record ReconcileReport
{
    public static ReconcileReport Empty { get; } = new([], []);

    public ReconcileReport(IEnumerable<Violation> blocking, IEnumerable<Violation> warnings)
    {
        Blocking = ValueList<Violation>.From(blocking);
        Warnings = ValueList<Violation>.From(warnings);
    }

    public IReadOnlyList<Violation> Blocking { get; }

    public IReadOnlyList<Violation> Warnings { get; }

    public bool IsBlocking => Blocking.Count > 0;
}
