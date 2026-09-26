namespace AgentWorkflow.Domain.Primitives;

public sealed record Versioned<T>(T Value, ConcurrencyToken Token, ReconcileReport? Store = null)
{
    public ConcurrencyToken Token { get; } = Token ?? throw new ArgumentNullException(nameof(Token));

    public ReconcileReport Store { get; } = Store ?? ReconcileReport.Empty;
}
