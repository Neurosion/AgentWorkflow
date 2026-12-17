using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;

namespace AgentWorkflow.Application.Flows;

// Read-only resilience over a store: Get, Find and Tokens retry transient faults with backoff and feed a circuit breaker, under the same
// Engine:Retry settings as Fire. Everything else (Apply, Create, Delete, Restore, counters, leases, Place) passes straight through:
// a write may already have happened, so it is never repeated here. Violations are answers, not faults: only thrown transient
// exceptions are retried. While the breaker is open reads fail fast with ItemIndexUnavailableException (code `circuit-open`).
// Inside a request (RequestMemo.Current) reads go through its memo, outside the retry, and writes keep the memo in step.
public class ResilientStore : IStateStore, IItemIndex, IItemTokenReader, IItemCreator, IItemDeleter, IItemRestorer, IItemLeaser, IIdCounter
{
    private readonly IStateStore _store;
    private readonly IItemIndex _index;
    private readonly IItemTokenReader _tokens;
    private readonly IItemCreator _creator;
    private readonly IItemDeleter _deleter;
    private readonly IItemRestorer _restorer;
    private readonly IItemLeaser _leaser;
    private readonly IIdCounter _counter;
    private readonly Polly.ResiliencePipeline<object?> _reads;

    // inner must offer every capability the engine uses (both shipped stores do); otherwise ArgumentException.
    protected ResilientStore(IStateStore inner, FireRetryOptions options, TimeProvider? clock, Action<int, TimeSpan>? onRetry)
    {
        _store = inner;
        _index = Need<IItemIndex>(inner);
        _tokens = inner as IItemTokenReader ?? new PerItemTokens(inner);
        _creator = Need<IItemCreator>(inner);
        _deleter = Need<IItemDeleter>(inner);
        _restorer = Need<IItemRestorer>(inner);
        _leaser = Need<IItemLeaser>(inner);
        _counter = Need<IIdCounter>(inner);
        _reads = ResiliencePipelines.Build<object?>(options, clock, o => IsTransient(o.Exception), o => IsTransient(o.Exception), onRetry);
    }

    // The wrapped store; a store that also lays parts out (IPartPlacer) keeps that capability.
    public static ResilientStore Wrap(IStateStore inner, FireRetryOptions options, TimeProvider? clock = null, Action<int, TimeSpan>? onRetry = null) =>
        inner is IPartPlacer placer
            ? new Placing(inner, placer, options, clock, onRetry)
            : new ResilientStore(inner, options, clock, onRetry);

    public const string CircuitOpen = "circuit-open";

    // The store this wraps.
    public IStateStore Inner => _store;

    // Thrown by the store when it cannot list or read: an outage that may pass. Not cancellation, not a violation.
    internal static bool IsTransient(Exception? e) =>
        e is ItemIndexUnavailableException or IOException or HttpRequestException or TimeoutException;

    private static T Need<T>(IStateStore inner) where T : class =>
        inner as T ?? throw new ArgumentException($"The store must implement {typeof(T).Name}.", nameof(inner));

    private async Task<T> Read<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct)
    {
        try
        {
            return (T)(await _reads.ExecuteAsync(async token => (object?)await read(token), ct))!;
        }
        catch (Polly.CircuitBreaker.BrokenCircuitException)
        {
            throw new ItemIndexUnavailableException(new Violation(CircuitOpen, "Reads are paused after repeated store faults; try again shortly."));
        }
    }

    public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct)
    {
        var memo = RequestMemo.Current;
        var result = memo is null
            ? Read(token => _store.Get(itemId, token), ct)
            : memo.Get(itemId, () => Read(token => _store.Get(itemId, token), ct));
        return result;
    }

    public async Task<Outcome<ItemSnapshot?>> Fetch(string itemId, CancellationToken ct)
    {
        Violation? failure = null;
        Task<ItemSnapshot?> Fetching() => Read(async token =>
        {
            var fetched = await _store.Fetch(itemId, token);
            failure = fetched.Violation;
            return fetched.Value;
        }, ct);
        var memo = RequestMemo.Current;
        var item = memo is null ? await Fetching() : await memo.Get(itemId, Fetching);
        var result = failure is { } v ? Outcome<ItemSnapshot?>.Fail(v) : Outcome.Ok(item);
        return result;
    }

    public bool ListingIsCheap => _index.ListingIsCheap;

    public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default)
    {
        var memo = RequestMemo.Current;
        var result = memo is null
            ? Read(token => _index.Find(filter, token), ct)
            : memo.Find(filter, f => Read(async token => await Listed(memo, f, token), ct));
        return result;
    }

    // A memoised listing goes through Search so the memo also learns which items could not be decoded.
    private async Task<IReadOnlyList<ItemSnapshot>> Listed(RequestMemo memo, ItemFilter filter, CancellationToken token)
    {
        var searched = await _index.Search(filter, token);
        memo.NoteUnreadable(searched.Unreadable);
        return searched.Items;
    }

    // Retried like Find and answered from the request memo like it; the unreadable list is every one the request's reads have found.
    public async Task<FindResult> Search(ItemFilter filter, CancellationToken ct = default)
    {
        var memo = RequestMemo.Current;
        if (memo is null) return await Read(token => _index.Search(filter, token), ct);
        var items = await memo.Find(filter, f => Read(async token => await Listed(memo, f, token), ct));
        var result = new FindResult(items, memo.Unreadable());
        return result;
    }

    // Never answered from the memo: callers read tokens to verify against the store itself.
    public async Task<IReadOnlyDictionary<string, long>> Tokens(IReadOnlyCollection<string> itemIds, CancellationToken ct = default)
    {
        var result = await Read(token => _tokens.Tokens(itemIds, token), ct);
        RequestMemo.Current?.Checked(itemIds, result);
        return result;
    }

    public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
        Wrote(() => _store.Apply(itemId, expectedToken, ops, ct));

    public Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default) => Wrote(() => _creator.Create(seed, ct));

    public async Task<Outcome<bool>> Delete(string itemId, long expectedToken, CancellationToken ct = default)
    {
        var memo = RequestMemo.Current;
        var result = await Guarded(memo, () => _deleter.Delete(itemId, expectedToken, ct));
        memo?.Deleted(itemId, result);
        return result;
    }

    public Task<Outcome<ItemSnapshot>> Restore(ItemSnapshot image, long expectedToken, CancellationToken ct = default) =>
        Wrote(() => _restorer.Restore(image, expectedToken, ct));

    // A refused lease means a rival holds the item and may have written it: later reads in this request ask the store.
    public async Task<Outcome<LeaseHandle>> Acquire(string itemId, string owner, TimeSpan ttl, CancellationToken ct = default)
    {
        var memo = RequestMemo.Current;
        var result = await Guarded(memo, () => _leaser.Acquire(itemId, owner, ttl, ct));
        if (!result.IsOk) memo?.Clear();
        return result;
    }

    public Task<Outcome<bool>> Release(LeaseHandle handle, CancellationToken ct = default) => _leaser.Release(handle, ct);

    public Task<Outcome<long>> Next(string key, long floor, CancellationToken ct = default) => _counter.Next(key, floor, ct);

    public Task<Outcome<bool>> Release(string key, long number, CancellationToken ct = default) => _counter.Release(key, number, ct);

    private static async Task<Outcome<ItemSnapshot>> Wrote(Func<Task<Outcome<ItemSnapshot>>> write)
    {
        var memo = RequestMemo.Current;
        var result = await Guarded(memo, write);
        memo?.Wrote(result);
        return result;
    }

    // A write that throws may or may not have landed.
    private static async Task<T> Guarded<T>(RequestMemo? memo, Func<Task<T>> write)
    {
        try
        {
            return await write();
        }
        catch
        {
            memo?.Clear();
            throw;
        }
    }

    private sealed class Placing(IStateStore inner, IPartPlacer placer, FireRetryOptions options, TimeProvider? clock, Action<int, TimeSpan>? onRetry)
        : ResilientStore(inner, options, clock, onRetry), IPartPlacer
    {
        public Outcome<IReadOnlyList<Violation>> Place(PartLayout layout) => placer.Place(layout);
    }
}
