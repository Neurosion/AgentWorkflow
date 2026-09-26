using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Persistence;

public interface IWriter<TId, TAggregate>
{
    // Writes only pending changes. Stale expected → precondition-failed, nothing written, no retry.
    // Null expected = create-if-absent; an existing id → already-exists, nothing written.
    Task<Outcome<ConcurrencyToken>> SaveAsync(TAggregate aggregate, ConcurrencyToken? expected, CancellationToken ct);
}
