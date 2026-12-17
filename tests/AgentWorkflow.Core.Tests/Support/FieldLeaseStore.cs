namespace AgentWorkflow.Core.Tests;

// Test-only wrapper that deliberately does NOT offer IItemLeaser, so PlanLeaseExecutor takes its field-lease fallback.
// Counts and can fail Apply per item like FailingStore. Internal so the wrapper-forwarding discovery ignores it.
internal sealed class FieldLeaseStore(IStateStore inner, Func<string, int, Violation?>? failApply = null)
    : IStateStore, IItemIndex, IItemCreator, IItemDeleter, IItemRestorer
{
    private readonly Dictionary<string, int> _calls = new();

    public int Calls(string itemId) => _calls.GetValueOrDefault(itemId);

    public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) => inner.Get(itemId, ct);

    public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct)
    {
        int n;
        lock (_calls) n = _calls[itemId] = _calls.GetValueOrDefault(itemId) + 1;
        var fail = failApply?.Invoke(itemId, n);
        return fail is null ? inner.Apply(itemId, expectedToken, ops, ct) : Task.FromResult(Outcome<ItemSnapshot>.Fail(fail));
    }

    public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) => ((IItemIndex)inner).Find(filter, ct);

    public Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default) => ((IItemCreator)inner).Create(seed, ct);

    public Task<Outcome<bool>> Delete(string itemId, long expectedToken, CancellationToken ct = default) =>
        ((IItemDeleter)inner).Delete(itemId, expectedToken, ct);

    public Task<Outcome<ItemSnapshot>> Restore(ItemSnapshot image, long expectedToken, CancellationToken ct = default) =>
        ((IItemRestorer)inner).Restore(image, expectedToken, ct);
}
