using System.Globalization;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// Re-check events for level-triggered rollups. Only runs when some action listens for `child-settled`.
// After a commit that changes an item's state: tell its parent, and re-check the item itself if its new state listens.
// After a commit that creates items: tell each new item's parent. The listening action's guard decides whether anything moves,
// so a settled parent stops re-firing: a non-matching event is dropped, and an advance into a state without a listener ends the chain.
internal sealed partial class Engine
{
    private readonly bool _settles = actions.Any(a => a.On.Name == WorkflowEvents.ChildSettled);

    // A parent that cannot be read is a violation, not a skipped rollup. The write is only in the overlay, so the refusal discards it:
    // nothing is stored and the caller learns the parent's child-settled check could not run.
    private async Task<Violation?> EnqueueSettles(Run run, ItemSnapshot before, ItemSnapshot after, IEnumerable<WriteOp> ops, string causedBy, CancellationToken ct)
    {
        if (!_settles) return null;
        var parents = new List<string>();
        if (before.State != after.State)
        {
            if (ParentOf(after.Fields) is { } parent) parents.Add(parent);
            if (actions.Any(a => a.From == after.State && a.On.Name == WorkflowEvents.ChildSettled && AppliesTo(a, after)))
                run.Queue.Enqueue(new Event(WorkflowEvents.ChildSettled, after.Id, System, WithCausedBy(new Dictionary<string, object?>(), causedBy)));
        }
        parents.AddRange(ops.OfType<CreateItem>().Select(c => ParentOf(c.Fields)).OfType<string>());
        foreach (var id in parents.Distinct(StringComparer.Ordinal))
        {
            var fetched = await store.Fetch(id, ct);
            if (!fetched.IsOk) return fetched.Violation;
            if (fetched.Value is not null)
                run.Queue.Enqueue(new Event(WorkflowEvents.ChildSettled, id, System, WithCausedBy(new Dictionary<string, object?>(), causedBy)));
        }
        return null;
    }

    private static string? ParentOf(IReadOnlyDictionary<string, object?> fields) =>
        fields.TryGetValue(HierarchyFields.Parent, out var v) && Convert.ToString(v, CultureInfo.InvariantCulture) is { Length: > 0 } s ? s : null;
}
