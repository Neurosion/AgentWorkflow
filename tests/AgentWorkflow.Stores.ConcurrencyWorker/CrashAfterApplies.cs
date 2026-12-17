using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;

namespace AgentWorkflow.Stores.ConcurrencyWorker;

// A file store that kills its own process on the k-th Apply or Create, after that write reached disk: the crash lands inside a plan's steps.
// The decorator sits at the store seam, under the tracing and retry wrappers the host puts around a store.
internal sealed class CrashAfterApplies(FileStateStore inner, int k, Action<string>? fail = null) : IStateStore, IItemIndex, IItemCreator, IItemDeleter, IItemRestorer, IItemLeaser, IIdCounter
{
    private int _applies;
    private readonly Action<string> _fail = fail ?? Die;

    // Ends the process at once with no finally, no rollback and no Windows Error Reporting dialog (Environment.FailFast opens one per crash).
    // Kill is asynchronous; the wait keeps the plan from running on before it lands.
    private static void Die(string reason)
    {
        Console.Error.WriteLine(reason);
        System.Diagnostics.Process.GetCurrentProcess().Kill();
        Thread.Sleep(Timeout.Infinite);
    }

    private void CountWrite()
    {
        // k = 0 never fires.
        if (k > 0 && Interlocked.Increment(ref _applies) >= k) _fail($"crash after write {k}");
    }

    public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) => inner.Get(itemId, ct);

    public Task<Outcome<ItemSnapshot?>> Fetch(string itemId, CancellationToken ct) => ((IStateStore)inner).Fetch(itemId, ct);

    public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) => inner.Find(filter, ct);

    public async Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct)
    {
        var result = await inner.Apply(itemId, expectedToken, ops, ct);
        if (result.IsOk) CountWrite();
        return result;
    }

    public async Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default)
    {
        var result = await inner.Create(seed, ct);
        if (result.IsOk) CountWrite();
        return result;
    }

    public Task<Outcome<bool>> Delete(string itemId, long expectedToken, CancellationToken ct = default) => inner.Delete(itemId, expectedToken, ct);

    public Task<Outcome<ItemSnapshot>> Restore(ItemSnapshot image, long expectedToken, CancellationToken ct = default) => inner.Restore(image, expectedToken, ct);

    public Task<Outcome<LeaseHandle>> Acquire(string itemId, string owner, TimeSpan ttl, CancellationToken ct = default) => inner.Acquire(itemId, owner, ttl, ct);

    public Task<Outcome<bool>> Release(LeaseHandle handle, CancellationToken ct = default) => inner.Release(handle, ct);

    public Task<Outcome<long>> Next(string key, long floor, CancellationToken ct = default) => inner.Next(key, floor, ct);

    public Task<Outcome<bool>> Release(string key, long number, CancellationToken ct = default) => inner.Release(key, number, ct);
}
