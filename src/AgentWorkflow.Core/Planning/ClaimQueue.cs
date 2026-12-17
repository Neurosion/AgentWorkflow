using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// One candidate and the routes that may take it, in definition order.
public sealed record QueueEntry(ItemSnapshot Item, IReadOnlyList<ClaimRoute> Routes);

// The queue as one scan saw it: entries in ItemOrder.Default, and the items the store listed but could not read.
public sealed record QueueScan(IReadOnlyList<QueueEntry> Entries, IReadOnlyList<Violation> Unreadable);

// The one claim queue of a role and actor, shared by claim_next, the ready listing and the run loop's candidates.
// All routes are merged into one list; an item sits in one state, so it is listed once, with the routes of that state.
public static class ClaimQueue
{
    // narrow: States restrict the route states (an item must be in one of them), Fields narrow the store listing.
    // accept: a predicate on the items found, applied before ordering so ancestors are read only for kept candidates.
    public static async Task<QueueScan> Scan(
        IReadOnlyList<ClaimRoute> routes, IItemIndex index, string actor, ItemFilter? narrow, CancellationToken ct,
        Func<ItemSnapshot, bool>? accept = null, IClock? clock = null)
    {
        var byState = routes.GroupBy(r => r.State, StringComparer.Ordinal).ToList();
        var found = new List<ItemSnapshot>();
        var unreadable = new List<Violation>();
        var routesOf = new Dictionary<string, IReadOnlyList<ClaimRoute>>(StringComparer.Ordinal);
        foreach (var group in byState)
        {
            if (narrow?.States is { } states && !states.Contains(group.Key, StringComparer.Ordinal)) continue;
            var searched = await index.Search(new ItemFilter([group.Key], narrow?.Fields, narrow?.Present), ct);
            unreadable.AddRange(searched.Unreadable);
            foreach (var item in searched.Items.Where(i => accept?.Invoke(i) ?? true))
            {
                var open = group.Where(r => Offered(r, item)).ToList();
                if (open.Count == 0) continue;
                routesOf[item.Id] = open;
                found.Add(item);
            }
        }
        var sorted = await ItemOrder.Sort(found, ItemOrder.Default, new OrderContext(index, actor, Clock: clock), ct);
        var entries = sorted.Select(i => new QueueEntry(i, routesOf[i.Id])).ToList();
        return new QueueScan(entries, unreadable);
    }

    private static bool Offered(ClaimRoute route, ItemSnapshot item)
    {
        var type = item.Fields.GetValueOrDefault(HierarchyFields.Type) as string;
        var offered = route.Filters is not { Count: > 0 } filters || filters.Where(f => f.Type == type).All(f =>
            item.Fields.GetValueOrDefault(f.Part) is string value && f.Values.Contains(value, StringComparer.Ordinal));
        return offered;
    }
}
