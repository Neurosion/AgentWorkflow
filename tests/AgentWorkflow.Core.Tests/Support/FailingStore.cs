namespace AgentWorkflow.Core.Tests;

// Test-only wrapper: forwards every capability of the inner store (Get, Apply, IItemIndex, IItemCreator, IItemDeleter, IItemRestorer, IItemLeaser) and injects Apply and Create failures.
public sealed class FailingStore(IStateStore inner, Func<string, int, Violation?> failApply, Func<string, Violation?>? failCreate = null) : IStateStore, IItemIndex, IItemCreator, IItemDeleter, IItemRestorer, IItemLeaser, IIdCounter
{
    private readonly Dictionary<string, int> _calls = new();

    public int Calls(string itemId) => _calls.GetValueOrDefault(itemId);

    public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) => inner.Get(itemId, ct);

    public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct)
    {
        int n;
        lock (_calls) n = _calls[itemId] = _calls.GetValueOrDefault(itemId) + 1;
        var fail = failApply(itemId, n);
        return fail is null ? inner.Apply(itemId, expectedToken, ops, ct) : Task.FromResult(Outcome<ItemSnapshot>.Fail(fail));
    }

    public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) =>
        ((IItemIndex)inner).Find(filter, ct);

    public Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default) =>
        failCreate?.Invoke(seed.Id) is { } fail ? Task.FromResult(Outcome<ItemSnapshot>.Fail(fail)) : ((IItemCreator)inner).Create(seed, ct);

    public Task<Outcome<bool>> Delete(string itemId, long expectedToken, CancellationToken ct = default) =>
        ((IItemDeleter)inner).Delete(itemId, expectedToken, ct);

    public Task<Outcome<ItemSnapshot>> Restore(ItemSnapshot image, long expectedToken, CancellationToken ct = default) =>
        ((IItemRestorer)inner).Restore(image, expectedToken, ct);

    // Lease calls are not Apply calls: they never count toward or hit the injected faults.
    public Task<Outcome<LeaseHandle>> Acquire(string itemId, string owner, TimeSpan ttl, CancellationToken ct = default) =>
        ((IItemLeaser)inner).Acquire(itemId, owner, ttl, ct);

    public Task<Outcome<bool>> Release(LeaseHandle handle, CancellationToken ct = default) =>
        ((IItemLeaser)inner).Release(handle, ct);

    public Task<Outcome<long>> Next(string key, long floor, CancellationToken ct = default) => ((IIdCounter)inner).Next(key, floor, ct);

    public Task<Outcome<bool>> Release(string key, long number, CancellationToken ct = default) => ((IIdCounter)inner).Release(key, number, ct);
}
