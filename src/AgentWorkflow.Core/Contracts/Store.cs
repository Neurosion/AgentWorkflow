namespace AgentWorkflow.Core.Contracts;

// FROZEN CONTRACT.

public sealed record ItemSnapshot(string Id, string State, IReadOnlyDictionary<string, object?> Fields, long Token);

public interface IStateStore
{
    Task<ItemSnapshot?> Get(string itemId, CancellationToken ct);

    // Get that tells "no such item" from "this item could not be read": Ok(null) = missing, Failed = that item's own read error (`corrupt-item`: it exists but cannot be decoded)
    // (a store outage still throws, as Get does). A caller that would act on a missing item (pass a guard, release an id) uses this,
    // so a read error is refused rather than read as absence. The default is for stores whose Get has no per-item errors.
    async Task<Outcome<ItemSnapshot?>> Fetch(string itemId, CancellationToken ct) => Outcome.Ok<ItemSnapshot?>(await Get(itemId, ct));

    // Token-checked and atomic: all SetState/SetField ops apply or none do. Stale token => Violation "stale-token".
    // Returns the new snapshot (token advanced). EmitEvent ops are ignored here.
    Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct);
}
