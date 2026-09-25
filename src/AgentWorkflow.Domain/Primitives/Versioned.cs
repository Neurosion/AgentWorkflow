namespace AgentWorkflow.Domain.Primitives;

public sealed record Versioned<T>(T Value, ConcurrencyToken Token)
{
    public ConcurrencyToken Token { get; } = Token ?? throw new ArgumentNullException(nameof(Token));
}
