using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Persistence;

// Reserving before creating means no two creates ever target one path (the store's create can't refuse a racing twin).
public interface IChildIdAllocator
{
    // Expected set → one attempt; stale → precondition-failed. Null → the current parent token; never retried here.
    Task<Outcome<ChildIdBlock>> ReserveAsync(
        WorkItemId parent, IReadOnlyDictionary<string, int> countBySuffix, ConcurrencyToken? expected, CancellationToken ct);
}
