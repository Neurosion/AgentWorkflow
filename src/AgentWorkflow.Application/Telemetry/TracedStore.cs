using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using Microsoft.Extensions.Logging;

namespace AgentWorkflow.Application.Telemetry;

// Times every call to a store (CallTelemetry.BeginStore): the one decorator composition puts around each store kind, so no store
// names a telemetry library. It keeps every capability ResilientStore needs, including the part placer; a store without a batch token
// read gets one Get per id, as ResilientStore would give it. While nothing listens each call goes straight to the store.
// A traced call passes its arguments as a tuple to a static lambda: a capturing lambda would allocate its closure on every call,
// traced or not.
// With a logger, each unreadable item a Fetch refuses or a Search lists is one Warning `store-unreadable` (item id, reason), traced or not.
public class TracedStore : IStateStore, IItemIndex, IItemTokenReader, IItemCreator, IItemDeleter, IItemRestorer, IItemLeaser, IIdCounter
{
    // The `op` tag of each store call.
    public static class Ops
    {
        public const string Get = "get";
        public const string Find = "find";
        public const string Tokens = "tokens";
        public const string Apply = "apply";
        public const string Create = "create";
        public const string Delete = "delete";
        public const string Restore = "restore";
        public const string Acquire = "acquire";
        public const string Release = "release";
        public const string Next = "next-id";
        public const string ReleaseId = "release-id";
    }

    private readonly IStateStore _store;
    private readonly IItemIndex _index;
    private readonly IItemTokenReader _tokens;
    private readonly IItemCreator _creator;
    private readonly IItemDeleter _deleter;
    private readonly IItemRestorer _restorer;
    private readonly IItemLeaser _leaser;
    private readonly IIdCounter _counter;
    private readonly ILogger? _logger;

    protected TracedStore(IStateStore inner, ILogger? logger = null)
    {
        _store = inner;
        _logger = logger;
        _index = Need<IItemIndex>(inner);
        _tokens = inner as IItemTokenReader ?? new PerItemTokens(this);
        _creator = Need<IItemCreator>(inner);
        _deleter = Need<IItemDeleter>(inner);
        _restorer = Need<IItemRestorer>(inner);
        _leaser = Need<IItemLeaser>(inner);
        _counter = Need<IIdCounter>(inner);
    }

    public static TracedStore Wrap(IStateStore inner, ILogger? logger = null) =>
        inner is IPartPlacer placer ? new Placing(inner, placer, logger) : new TracedStore(inner, logger);

    // The store this times.
    public IStateStore Inner => _store;

    private static T Need<T>(IStateStore inner) where T : class =>
        inner as T ?? throw new ArgumentException($"The store must implement {typeof(T).Name}.", nameof(inner));

    public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) =>
        CallTelemetry.Enabled ? Seen((_store, itemId, ct), static a => a._store.Get(a.itemId, a.ct)) : _store.Get(itemId, ct);

    public Task<Outcome<ItemSnapshot?>> Fetch(string itemId, CancellationToken ct)
    {
        var fetching = CallTelemetry.Enabled ? Fetched((_store, itemId, ct), static a => a._store.Fetch(a.itemId, a.ct)) : _store.Fetch(itemId, ct);
        return _logger is null ? fetching : LogRefusal(fetching);
    }

    public bool ListingIsCheap => _index.ListingIsCheap;

    public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) =>
        CallTelemetry.Enabled ? Listed((_index, filter, ct), static a => a._index.Find(a.filter, a.ct)) : _index.Find(filter, ct);

    // Find that also lists the notes it could not decode; see IItemIndex.Search.
    public async Task<FindResult> Search(ItemFilter filter, CancellationToken ct = default)
    {
        var result = CallTelemetry.Enabled
            ? await Timed(Ops.Find, (_index, filter, ct), static a => a._index.Search(a.filter, a.ct), static _ => true)
            : await _index.Search(filter, ct);
        if (CallTelemetry.Enabled && CallTelemetry.Current?.Item is { } named) CallTelemetry.Saw(result.Items.FirstOrDefault(i => i.Id == named));
        foreach (var bad in result.Unreadable) Warn(bad);
        return result;
    }

    private async Task<Outcome<ItemSnapshot?>> LogRefusal(Task<Outcome<ItemSnapshot?>> fetching)
    {
        var fetched = await fetching;
        if (!fetched.IsOk && fetched.Violation!.Code == "corrupt-item") Warn(fetched.Violation);
        return fetched;
    }

    private void Warn(Violation unreadable) =>
        _logger?.LogWarning("store-unreadable: item {ItemId}: {Reason}", unreadable.Target, unreadable.Message);

    public Task<IReadOnlyDictionary<string, long>> Tokens(IReadOnlyCollection<string> itemIds, CancellationToken ct = default) =>
        CallTelemetry.Enabled
            ? Timed(Ops.Tokens, (_tokens, itemIds, ct), static a => a._tokens.Tokens(a.itemIds, a.ct), static _ => true)
            : _tokens.Tokens(itemIds, ct);

    public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
        CallTelemetry.Enabled
            ? Answered(Ops.Apply, (_store, itemId, expectedToken, ops, ct), static a => a._store.Apply(a.itemId, a.expectedToken, a.ops, a.ct))
            : _store.Apply(itemId, expectedToken, ops, ct);

    public Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default) =>
        CallTelemetry.Enabled ? Answered(Ops.Create, (_creator, seed, ct), static a => a._creator.Create(a.seed, a.ct)) : _creator.Create(seed, ct);

    public Task<Outcome<bool>> Delete(string itemId, long expectedToken, CancellationToken ct = default) =>
        CallTelemetry.Enabled
            ? Answered(Ops.Delete, (_deleter, itemId, expectedToken, ct), static a => a._deleter.Delete(a.itemId, a.expectedToken, a.ct))
            : _deleter.Delete(itemId, expectedToken, ct);

    public Task<Outcome<ItemSnapshot>> Restore(ItemSnapshot image, long expectedToken, CancellationToken ct = default) =>
        CallTelemetry.Enabled
            ? Answered(Ops.Restore, (_restorer, image, expectedToken, ct), static a => a._restorer.Restore(a.image, a.expectedToken, a.ct))
            : _restorer.Restore(image, expectedToken, ct);

    public Task<Outcome<LeaseHandle>> Acquire(string itemId, string owner, TimeSpan ttl, CancellationToken ct = default) =>
        CallTelemetry.Enabled
            ? Answered(Ops.Acquire, (_leaser, itemId, owner, ttl, ct), static a => a._leaser.Acquire(a.itemId, a.owner, a.ttl, a.ct))
            : _leaser.Acquire(itemId, owner, ttl, ct);

    public Task<Outcome<bool>> Release(LeaseHandle handle, CancellationToken ct = default) =>
        CallTelemetry.Enabled ? Answered(Ops.Release, (_leaser, handle, ct), static a => a._leaser.Release(a.handle, a.ct)) : _leaser.Release(handle, ct);

    public Task<Outcome<long>> Next(string key, long floor, CancellationToken ct = default) =>
        CallTelemetry.Enabled ? Answered(Ops.Next, (_counter, key, floor, ct), static a => a._counter.Next(a.key, a.floor, a.ct)) : _counter.Next(key, floor, ct);

    public Task<Outcome<bool>> Release(string key, long number, CancellationToken ct = default) =>
        CallTelemetry.Enabled
            ? Answered(Ops.ReleaseId, (_counter, key, number, ct), static a => a._counter.Release(a.key, a.number, a.ct))
            : _counter.Release(key, number, ct);

    private static async Task<ItemSnapshot?> Seen<TArgs>(TArgs args, Func<TArgs, Task<ItemSnapshot?>> read)
    {
        var item = await Timed(Ops.Get, args, read, static _ => true);
        CallTelemetry.Saw(item);
        return item;
    }

    private static async Task<Outcome<ItemSnapshot?>> Fetched<TArgs>(TArgs args, Func<TArgs, Task<Outcome<ItemSnapshot?>>> read)
    {
        var fetched = await Timed(Ops.Get, args, read, static o => o.IsOk);
        CallTelemetry.Saw(fetched.Value);
        return fetched;
    }

    private static async Task<IReadOnlyList<ItemSnapshot>> Listed<TArgs>(TArgs args, Func<TArgs, Task<IReadOnlyList<ItemSnapshot>>> find)
    {
        var items = await Timed(Ops.Find, args, find, static _ => true);
        if (CallTelemetry.Current?.Item is { } named) CallTelemetry.Saw(items.FirstOrDefault(i => i.Id == named));
        return items;
    }

    private static Task<Outcome<T>> Answered<TArgs, T>(string op, TArgs args, Func<TArgs, Task<Outcome<T>>> write) =>
        Timed(op, args, write, static o => o.IsOk);

    private static async Task<T> Timed<TArgs, T>(string op, TArgs args, Func<TArgs, Task<T>> call, Func<T, bool> ok)
    {
        using var step = CallTelemetry.BeginStore(op);
        try
        {
            var result = await call(args);
            if (!ok(result)) step?.Fail(op);
            return result;
        }
        catch (Exception e)
        {
            step?.Fail(e.GetType().Name);
            throw;
        }
    }

    private sealed class Placing(IStateStore inner, IPartPlacer placer, ILogger? logger) : TracedStore(inner, logger), IPartPlacer
    {
        public Outcome<IReadOnlyList<Violation>> Place(PartLayout layout) => placer.Place(layout);
    }
}

// Times every plan-log call (CallTelemetry.BeginStore, ops `plan-log.*`), the store the commit step writes besides the items.
// Arguments ride as a tuple into a static lambda, as in TracedStore, so an untraced call allocates no closure.
public sealed class TracedPlanLog(IPlanLog inner) : IPlanLog
{
    public static class Ops
    {
        public const string Begin = "plan-log.begin";
        public const string Applied = "plan-log.applied";
        public const string AppliedSoFar = "plan-log.applied-so-far";
        public const string Close = "plan-log.close";
        public const string OpenPlanIds = "plan-log.open";
        public const string Read = "plan-log.read";
    }

    public Task<Outcome<bool>> Begin(string planId, IPlanSteps steps, IUndoable undo, IHasEffects effects, CancellationToken ct = default) =>
        CallTelemetry.Enabled
            ? Timed(Ops.Begin, (inner, planId, steps, undo, effects, ct), static a => a.inner.Begin(a.planId, a.steps, a.undo, a.effects, a.ct))
            : inner.Begin(planId, steps, undo, effects, ct);

    public Task<Outcome<bool>> Applied(string planId, LogApplied entry, CancellationToken ct = default) =>
        CallTelemetry.Enabled
            ? Timed(Ops.Applied, (inner, planId, entry, ct), static a => a.inner.Applied(a.planId, a.entry, a.ct))
            : inner.Applied(planId, entry, ct);

    public Task<Outcome<IReadOnlyList<LogApplied>>> AppliedSoFar(string planId, CancellationToken ct = default) =>
        CallTelemetry.Enabled
            ? Timed(Ops.AppliedSoFar, (inner, planId, ct), static a => a.inner.AppliedSoFar(a.planId, a.ct))
            : inner.AppliedSoFar(planId, ct);

    public Task<Outcome<bool>> Close(string planId, LogStatus status, CancellationToken ct = default) =>
        CallTelemetry.Enabled
            ? Timed(Ops.Close, (inner, planId, status, ct), static a => a.inner.Close(a.planId, a.status, a.ct))
            : inner.Close(planId, status, ct);

    public Task<Outcome<IReadOnlyList<string>>> OpenPlanIds(CancellationToken ct = default) =>
        CallTelemetry.Enabled ? Timed(Ops.OpenPlanIds, (inner, ct), static a => a.inner.OpenPlanIds(a.ct)) : inner.OpenPlanIds(ct);

    public Task<Outcome<PlanLogRecord?>> Read(string planId, CancellationToken ct = default) =>
        CallTelemetry.Enabled ? Timed(Ops.Read, (inner, planId, ct), static a => a.inner.Read(a.planId, a.ct)) : inner.Read(planId, ct);

    private static async Task<Outcome<T>> Timed<TArgs, T>(string op, TArgs args, Func<TArgs, Task<Outcome<T>>> call)
    {
        using var step = CallTelemetry.BeginStore(op);
        try
        {
            var result = await call(args);
            if (!result.IsOk) step?.Fail(op);
            return result;
        }
        catch (Exception e)
        {
            step?.Fail(e.GetType().Name);
            throw;
        }
    }
}
