using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Persistence;

public interface IReader<TId, TAggregate>
{
    ProviderCapabilities Capabilities { get; }

    Task<Versioned<TAggregate>?> GetAsync(TId id, CancellationToken ct);

    // Callers run Capabilities.Check first; a provider never narrows an unsupported spec into a partial result.
    IAsyncEnumerable<Versioned<TAggregate>> QueryAsync(ISpecification<TAggregate> spec, CancellationToken ct);
}
