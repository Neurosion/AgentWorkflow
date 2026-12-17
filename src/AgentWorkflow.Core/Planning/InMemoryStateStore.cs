using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

public sealed class InMemoryStateStore : IStateStore, IItemIndex, IItemCreator, IItemDeleter, IItemRestorer, IItemLeaser, IIdCounter
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ItemSnapshot> _items = new();
    private readonly Dictionary<string, LeaseHandle> _leases = new();
    private readonly Dictionary<string, long> _counters = new();
    private readonly TimeProvider _clock;

    public InMemoryStateStore(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    public void Seed(ItemSnapshot item)
    {
        lock (_gate) _items[item.Id] = item;
    }

    public Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_items.ContainsKey(seed.Id))
                return Task.FromResult(Outcome<ItemSnapshot>.Fail("item-exists", $"Item '{seed.Id}' already exists."));
            _items[seed.Id] = seed;
            return Task.FromResult<Outcome<ItemSnapshot>>(new Outcome<ItemSnapshot>.Ok(seed));
        }
    }

    public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(_items.GetValueOrDefault(itemId));
    }

    public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(ItemFilterMatch.Select(_items.Values, filter));
    }

    public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(ApplyLocked(itemId, expectedToken, ops));
    }

    public Task<Outcome<bool>> Delete(string itemId, long expectedToken, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var check = CheckToken(itemId, expectedToken);
            if (!check.IsOk) return Task.FromResult(Outcome<bool>.Fail(check.Violation!));
            _items.Remove(itemId);
            return Task.FromResult<Outcome<bool>>(new Outcome<bool>.Ok(true));
        }
    }

    // Image.Token is ignored; fields not in the image are dropped.
    public Task<Outcome<ItemSnapshot>> Restore(ItemSnapshot image, long expectedToken, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var check = CheckToken(image.Id, expectedToken);
            if (!check.IsOk) return Task.FromResult(check);
            var next = new ItemSnapshot(image.Id, image.State, new Dictionary<string, object?>(image.Fields), check.Value!.Token + 1);
            _items[image.Id] = next;
            return Task.FromResult<Outcome<ItemSnapshot>>(new Outcome<ItemSnapshot>.Ok(next));
        }
    }

    private Outcome<ItemSnapshot> CheckToken(string itemId, long expectedToken)
    {
        if (!_items.TryGetValue(itemId, out var current))
            return Outcome<ItemSnapshot>.Fail("unknown-item", $"Unknown item '{itemId}'.");
        return current.Token != expectedToken
            ? Outcome<ItemSnapshot>.Fail("stale-token", $"Expected token {expectedToken}, current {current.Token}.")
            : new Outcome<ItemSnapshot>.Ok(current);
    }

    private Outcome<ItemSnapshot> ApplyLocked(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops)
    {
        if (!_items.TryGetValue(itemId, out var current))
            return Outcome<ItemSnapshot>.Fail("unknown-item", $"Unknown item '{itemId}'.");
        if (current.Token != expectedToken)
            return Outcome<ItemSnapshot>.Fail("stale-token", $"Expected token {expectedToken}, current {current.Token}.");

        var next = Build(current, ops);
        _items[itemId] = next;
        return new Outcome<ItemSnapshot>.Ok(next);
    }

    // Builds from copies, so the stored snapshot is never mutated.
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

    public Task<Outcome<long>> Next(string key, long floor, CancellationToken ct = default)
    {
        if (!ItemIds.IsSafe(key)) return Task.FromResult(Outcome<long>.Fail("invalid-item-id", $"Counter key '{key}' is not a safe path segment."));
        lock (_gate)
        {
            var next = Math.Max(_counters.GetValueOrDefault(key), floor) + 1;
            _counters[key] = next;
            return Task.FromResult<Outcome<long>>(new Outcome<long>.Ok(next));
        }
    }

    public Task<Outcome<bool>> Release(string key, long number, CancellationToken ct = default)
    {
        if (!ItemIds.IsSafe(key)) return Task.FromResult(Outcome<bool>.Fail("invalid-item-id", $"Counter key '{key}' is not a safe path segment."));
        lock (_gate)
        {
            if (_counters.GetValueOrDefault(key) != number) return Task.FromResult<Outcome<bool>>(new Outcome<bool>.Ok(false));
            _counters[key] = number - 1;
            return Task.FromResult<Outcome<bool>>(new Outcome<bool>.Ok(true));
        }
    }

    // Leases live beside the items, never in them: Get/Find/tokens are unaffected.
    public Task<Outcome<LeaseHandle>> Acquire(string itemId, string owner, TimeSpan ttl, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            if (_leases.TryGetValue(itemId, out var held) && held.Owner != owner && held.Until > now)
                return Task.FromResult(Outcome<LeaseHandle>.Fail(PlanCodes.PlanContended, $"Item '{itemId}' is leased by '{held.Owner}'."));
            var handle = new LeaseHandle(itemId, owner, now + ttl);
            _leases[itemId] = handle;
            return Task.FromResult<Outcome<LeaseHandle>>(new Outcome<LeaseHandle>.Ok(handle));
        }
    }

    public Task<Outcome<bool>> Release(LeaseHandle handle, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var match = _leases.TryGetValue(handle.ItemId, out var held) && held == handle;
            if (match) _leases.Remove(handle.ItemId);
            return Task.FromResult<Outcome<bool>>(new Outcome<bool>.Ok(match));
        }
    }
}
