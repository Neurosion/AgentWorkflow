using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// After the inner execution commits, runs each PlannedAfter in order against the item's current stored state.
// Failures are recorded in ExecResult.AfterFailures; state is kept. A Writes-effect after cannot write: its buffer is dropped
// (same as Engine.RunAfter).
public sealed class EffectsExecutor<TPlan>(IPlanExecutor<TPlan> inner, ICommandRegistry registry, IStateStore store) : IPlanExecutor<TPlan>
    where TPlan : IHasEffects
{
    private sealed class DiscardBuffer : IWriteBuffer
    {
        public void Add(WriteOp op)
        {
        }
    }

    public async Task<Outcome<ExecResult>> Execute(TPlan plan, CancellationToken ct = default)
    {
        var result = await inner.Execute(plan, ct);
        if (!result.IsOk) return result;

        var failures = new List<AfterFailure>(result.Value!.AfterFailures);
        var followUps = new List<Event>(result.Value.FollowUps ?? []);
        foreach (var after in plan.Effects)
        {
            var (failure, followUp) = await Run(after, ct);
            if (failure is not null) failures.Add(failure);
            if (followUp is not null) followUps.Add(followUp);
        }
        return new Outcome<ExecResult>.Ok(result.Value with { AfterFailures = failures, FollowUps = followUps });
    }

    // A `fire` step that ran gives the event the caller submits; a failure (including stdout that is not one JSON object) gives no event.
    private async Task<(AfterFailure? Failure, Event? FollowUp)> Run(PlannedAfter after, CancellationToken ct)
    {
        var fetched = await store.Fetch(after.ItemId, ct);
        if (!fetched.IsOk) return (Fail(after, fetched.Violation!), null);
        var item = fetched.Value;
        if (item is null) return (Fail(after, new Violation("unknown-item", $"Unknown item '{after.ItemId}'.")), null);
        var inputs = Resolve(after.Call.Inputs, after.Bag);
        if (!inputs.IsOk) return (Fail(after, inputs.Violation!), null);
        var invoked = await registry.Invoke(after.Call.Name, new CommandContext(item, after.Actor, inputs.Value!, new DiscardBuffer(), store as IItemIndex), ct);
        if (!invoked.IsOk) return (Fail(after, invoked.Violation!), null);
        var followed = AfterFire.Follow(after.Call, after.ItemId, Engine.ActorName(after.Bag), invoked.Value!.Value);
        return followed.IsOk ? (null, followed.Value) : (Fail(after, followed.Violation!), null);
    }

    private static AfterFailure Fail(PlannedAfter after, Violation v) => new(after.Action, after.Call.Name, v);

    // Mirrors Engine.Resolve (private there): `$a.b.0` against the bag captured at plan time.
    private static Outcome<IReadOnlyDictionary<string, object?>> Resolve(IReadOnlyDictionary<string, object?>? inputs, IReadOnlyDictionary<string, object?> bag)
    {
        var resolved = new Dictionary<string, object?>();
        foreach (var (key, value) in inputs ?? new Dictionary<string, object?>())
        {
            if (value is string s && s.StartsWith('$'))
            {
                if (!TryPath(bag, s[1..], out var found))
                    return Outcome<IReadOnlyDictionary<string, object?>>.Fail("unresolved-input", $"No value for '{s}'.");
                resolved[key] = found;
            }
            else resolved[key] = value;
        }
        return new Outcome<IReadOnlyDictionary<string, object?>>.Ok(resolved);
    }

    private static bool TryPath(IReadOnlyDictionary<string, object?> bag, string path, out object? found)
    {
        var segments = path.Split('.');
        found = null;
        if (!bag.TryGetValue(segments[0], out var current)) return false;
        foreach (var segment in segments.Skip(1))
            if (!TryStep(current, segment, out current)) return false;
        found = current;
        return true;
    }

    private static bool TryStep(object? current, string segment, out object? next)
    {
        next = null;
        switch (current)
        {
            case IReadOnlyDictionary<string, object?> map:
                return map.TryGetValue(segment, out next);
            case IReadOnlyList<object?> list when int.TryParse(segment, System.Globalization.NumberStyles.None, null, out var i) && i < list.Count:
                next = list[i];
                return true;
            default:
                return false;
        }
    }
}
