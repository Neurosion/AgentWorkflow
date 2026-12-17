using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// Write-recording view over a real store. Reads fall through to the inner store, writes stay in memory.
// The inner store is never written. Records the read set (id + inner token, first seen), per-item merged steps and pre-images.
// Requires an inner store that is also an IItemIndex (Find has no honest empty answer); ArgumentException otherwise.
// IItemCreator on the inner store is not needed: Create only records.
public sealed class OverlayStore : IStateStore, IItemIndex, IItemCreator
{
    private sealed class Touched
    {
        public required ItemSnapshot Current { get; set; }
        public required ItemSnapshot? Before { get; init; }
        public required long BaseToken { get; init; }
        public List<WriteOp> Ops { get; } = [];
    }

    private readonly IStateStore _inner;
    private readonly IItemIndex _index;
    private readonly object _gate = new();
    private readonly Dictionary<string, Touched> _touched = new();
    private readonly List<string> _touchOrder = [];
    private readonly Dictionary<string, long> _reads = new();
    private readonly List<string> _readOrder = [];

    public OverlayStore(IStateStore inner)
    {
        _inner = inner;
        _index = inner as IItemIndex ?? throw new ArgumentException("Inner store must implement IItemIndex.", nameof(inner));
    }

    public async Task<ItemSnapshot?> Get(string itemId, CancellationToken ct)
    {
        if (TryTouched(itemId, out var t)) return t.Current;
        var snap = await _inner.Get(itemId, ct);
        if (snap is not null) Record(snap);
        return snap;
    }

    public async Task<Outcome<ItemSnapshot?>> Fetch(string itemId, CancellationToken ct)
    {
        if (TryTouched(itemId, out var t)) return Outcome.Ok<ItemSnapshot?>(t.Current);
        var fetched = await _inner.Fetch(itemId, ct);
        if (fetched.Value is { } snap) Record(snap);
        return fetched;
    }

    public async Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct)
    {
        if (!TryTouched(itemId, out _))
        {
            var fetched = await _inner.Fetch(itemId, ct);
            if (!fetched.IsOk) return Outcome<ItemSnapshot>.Fail(fetched.Violation!);
            if (fetched.Value is not { } snap) return Outcome<ItemSnapshot>.Fail("unknown-item", $"Unknown item '{itemId}'.");
            Record(snap);
            Touch(snap, snap, snap.Token);
        }
        lock (_gate)
        {
            var t = _touched[itemId];
            if (t.Current.Token != expectedToken)
                return Outcome<ItemSnapshot>.Fail("stale-token", $"Expected token {expectedToken}, current {t.Current.Token}.");
            t.Ops.AddRange(ops);
            t.Current = Build(t.Current, ops);
            return new Outcome<ItemSnapshot>.Ok(t.Current);
        }
    }

    public async Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default)
    {
        if (TryTouched(seed.Id, out _))
            return Outcome<ItemSnapshot>.Fail("item-exists", $"Item '{seed.Id}' already exists.");
        var existing = await _inner.Fetch(seed.Id, ct);
        if (!existing.IsOk) return Outcome<ItemSnapshot>.Fail(existing.Violation!);
        if (existing.Value is not null)
            return Outcome<ItemSnapshot>.Fail("item-exists", $"Item '{seed.Id}' already exists.");
        lock (_gate)
        {
            if (_touched.ContainsKey(seed.Id))
                return Outcome<ItemSnapshot>.Fail("item-exists", $"Item '{seed.Id}' already exists.");
            Touch(seed, null, 0);
            return new Outcome<ItemSnapshot>.Ok(seed);
        }
    }

    public async Task<FindResult> Search(ItemFilter filter, CancellationToken ct = default)
    {
        var found = await Find(filter, ct);
        var inner = await _index.Search(new ItemFilter(), ct);
        // An id the overlay holds is readable here, whatever the inner store says of its stored copy.
        IReadOnlyList<Violation> unreadable;
        lock (_gate) unreadable = inner.Unreadable.Where(u => u.Target is null || !_touched.ContainsKey(u.Target)).ToList();
        return new FindResult(found, unreadable);
    }

    public async Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default)
    {
        // Overlay writes can move items in or out of the filter, so filter after merging, not in the inner store.
        var all = await _index.Find(new ItemFilter(), ct);
        List<ItemSnapshot> merged;
        lock (_gate)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            merged = [];
            foreach (var inner in all)
            {
                seen.Add(inner.Id);
                merged.Add(_touched.TryGetValue(inner.Id, out var t) ? t.Current : inner);
            }
            merged.AddRange(_touched.Values.Where(t => !seen.Contains(t.Current.Id)).Select(t => t.Current));
        }
        var result = ItemFilterMatch.Select(merged, filter);
        var innerById = all.ToDictionary(i => i.Id, StringComparer.Ordinal);
        foreach (var item in result)
            if (innerById.TryGetValue(item.Id, out var original)) Record(original);
        return result;
    }

    public IReadOnlyList<ReadEntry> Reads()
    {
        lock (_gate) return _readOrder.Select(id => new ReadEntry(id, _reads[id])).ToList();
    }

    public IReadOnlyList<PreImage> PreImages()
    {
        lock (_gate) return _touchOrder.Select(id => new PreImage(id, _touched[id].Before)).ToList();
    }

    // Created items: BaseToken 0, one CreateItem carrying the final state/fields; later emits follow it.
    public IReadOnlyList<PlannedStep> Steps()
    {
        lock (_gate)
            return _touchOrder.Select(id => _touched[id]).Select(t => new PlannedStep(t.Current.Id, t.BaseToken, StepOps(t))).ToList();
    }

    private static IReadOnlyList<WriteOp> StepOps(Touched t)
    {
        var merged = Merge(t.Ops);
        return t.Before is null ? [new CreateItem(t.Current.Id, t.Current.State, t.Current.Fields), .. merged.Where(IsSideEffect)] : merged;
    }

    private static bool IsSideEffect(WriteOp op) => op is not (SetState or SetField);

    // SetState (last), SetFields (first-seen order, last value), then emits/creates in original order.
    private static List<WriteOp> Merge(IEnumerable<WriteOp> ops)
    {
        var list = ops.ToList();
        var result = new List<WriteOp>();
        var lastState = list.OfType<SetState>().LastOrDefault();
        if (lastState is not null) result.Add(lastState);
        var fields = new Dictionary<string, SetField>();
        foreach (var f in list.OfType<SetField>()) fields[f.Name] = f;
        result.AddRange(fields.Values);
        result.AddRange(list.Where(IsSideEffect));
        return result;
    }

    private bool TryTouched(string id, out Touched touched)
    {
        lock (_gate) return _touched.TryGetValue(id, out touched!);
    }

    private void Touch(ItemSnapshot current, ItemSnapshot? before, long baseToken)
    {
        lock (_gate)
        {
            if (_touched.ContainsKey(current.Id)) return;
            _touched[current.Id] = new Touched { Current = current, Before = before, BaseToken = baseToken };
            _touchOrder.Add(current.Id);
        }
    }

    private void Record(ItemSnapshot innerSnapshot)
    {
        lock (_gate)
            if (_reads.TryAdd(innerSnapshot.Id, innerSnapshot.Token)) _readOrder.Add(innerSnapshot.Id);
    }

    private static ItemSnapshot Build(ItemSnapshot current, IReadOnlyList<WriteOp> ops)
    {
        var state = current.State;
        var fields = new Dictionary<string, object?>(current.Fields);
        foreach (var op in ops)
        {
            switch (op)
            {
                case SetState s: state = s.State; break;
                case SetField f: fields[f.Name] = f.Value; break;
            }
        }
        return current with { State = state, Fields = fields, Token = current.Token + 1 };
    }
}
