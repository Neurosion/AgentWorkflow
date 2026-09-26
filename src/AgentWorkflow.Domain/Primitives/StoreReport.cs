namespace AgentWorkflow.Domain.Primitives;

// Adapter read annotations (e.g. legacy layout); reconcile surfaces them with its own report.
public sealed record StoreReport
{
    public static StoreReport Empty { get; } = new([], []);

    public StoreReport(IEnumerable<Violation> blocking, IEnumerable<Violation> warnings)
    {
        Blocking = ValueList<Violation>.From(blocking);
        Warnings = ValueList<Violation>.From(warnings);
    }

    public IReadOnlyList<Violation> Blocking { get; }

    public IReadOnlyList<Violation> Warnings { get; }

    public bool IsBlocking => Blocking.Count > 0;
}
