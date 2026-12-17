namespace AgentWorkflow.Core.Tests;

// Test-only wrapper for a note that cannot be read (its own error, not an outage): Get answers null for it, as a store that hides
// the error behind absence does, and Fetch answers the read violation. Every other capability forwards to the inner store.
public sealed class ReadFaultStore(InMemoryStateStore inner, params string[] faulty) : IStateStore, IItemIndex, IItemCreator, IItemRestorer
{
    public static readonly Violation ReadError = new("obsidian-error", "boom");

    public HashSet<string> Faulty { get; } = [.. faulty];

    public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) =>
        Faulty.Contains(itemId) ? Task.FromResult<ItemSnapshot?>(null) : inner.Get(itemId, ct);

    public Task<Outcome<ItemSnapshot?>> Fetch(string itemId, CancellationToken ct) =>
        Faulty.Contains(itemId) ? Task.FromResult(Outcome<ItemSnapshot?>.Fail(ReadError)) : ((IStateStore)inner).Fetch(itemId, ct);

    public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
        inner.Apply(itemId, expectedToken, ops, ct);

    public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) => inner.Find(filter, ct);

    public Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default) => inner.Create(seed, ct);

    public Task<Outcome<ItemSnapshot>> Restore(ItemSnapshot image, long expectedToken, CancellationToken ct = default) =>
        inner.Restore(image, expectedToken, ct);
}
