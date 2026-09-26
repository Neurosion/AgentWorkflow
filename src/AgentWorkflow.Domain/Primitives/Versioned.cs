namespace AgentWorkflow.Domain.Primitives;

public sealed record Versioned<T>(T Value, ConcurrencyToken Token, StoreReport? Store = null)
{
    public ConcurrencyToken Token { get; } = Token ?? throw new ArgumentNullException(nameof(Token));

    public StoreReport Store { get; } = Store ?? StoreReport.Empty;
}
