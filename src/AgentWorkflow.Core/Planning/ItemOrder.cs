using System.Globalization;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// One sort key of an item order. Names: `held`, `priority`, `created-at`, `id`, `send-backs`. Descending flips the key's own direction.
public sealed record OrderKey(string Name, bool Descending = false);

// What the keys read besides the item: the index for ancestor walks, the actor for `held`, the clock for lease expiry, send-back counts per item id.
public sealed record OrderContext(
    IItemIndex Index, string Actor, IReadOnlyDictionary<string, int>? SendBacks = null, IClock? Clock = null);

// The one order items are claimed and listed in. `Default` is [held, priority, created-at, id]:
//   held        items the actor holds under a live lease first (a claim renews them)
//   priority    effective priority ascending, unset last; the top-level ancestor's `priority` (walk `parent` until an item has none), an item with no parent uses its own
//   created-at  oldest first; an item without the stamp (created before it existed) sorts before every stamped one
//   id          ordinal
//   send-backs  count from the context, more first with `desc`; an item with no count has zero
// A missing, unreadable or cyclic ancestor chain makes the priority unset: the candidate is still ordered, never dropped.
public static class ItemOrder
{
    public static IReadOnlyList<OrderKey> Default { get; } =
        [new("held"), new(HierarchyFields.Priority), new(SystemParts.CreatedAt), new("id")];

    public static async Task<IReadOnlyList<ItemSnapshot>> Sort(
        IEnumerable<ItemSnapshot> items, IReadOnlyList<OrderKey> keys, OrderContext context, CancellationToken ct)
    {
        var list = items.ToList();
        var effective = await Effective(list, context.Index, ct);
        var sorted = Order(list, keys, context, effective);
        return sorted;
    }

    // Sort over priorities already resolved by Effective.
    public static IReadOnlyList<ItemSnapshot> Order(
        IEnumerable<ItemSnapshot> items, IReadOnlyList<OrderKey> keys, OrderContext context, IReadOnlyDictionary<string, double?> effective)
    {
        var now = (context.Clock ?? new SystemClock()).UtcNow;
        var comparers = keys.Select(k => Compare(k, context, effective, now)).ToList();
        var comparer = Comparer<ItemSnapshot>.Create((a, b) =>
        {
            foreach (var compare in comparers)
                if (compare(a, b) is var c and not 0) return c;
            return 0;
        });
        var ordered = items.Order(comparer).ToList();
        return ordered;
    }

    // Ancestors are read through one ItemReads per call, so each is read at most once and a long walk switches to one listing.
    public static async Task<IReadOnlyDictionary<string, double?>> Effective(IEnumerable<ItemSnapshot> items, IItemIndex index, CancellationToken ct)
    {
        var reads = new ItemReads(index);
        var result = new Dictionary<string, double?>(StringComparer.Ordinal);
        foreach (var item in items)
            result[item.Id] = await Resolve(item, reads, ct);
        return result;
    }

    // The item's own numeric `priority`; null when unset or not a number.
    public static double? OwnPriority(ItemSnapshot item) => Number(item.Fields.GetValueOrDefault(HierarchyFields.Priority));

    private static Comparison<ItemSnapshot> Compare(
        OrderKey key, OrderContext context, IReadOnlyDictionary<string, double?> effective, DateTimeOffset now)
    {
        Comparison<ItemSnapshot> ascending = key.Name switch
        {
            "held" => (a, b) => Held(b, context.Actor, now).CompareTo(Held(a, context.Actor, now)),
            HierarchyFields.Priority => (a, b) => UnsetLast(effective.GetValueOrDefault(a.Id), effective.GetValueOrDefault(b.Id)),
            SystemParts.CreatedAt => (a, b) => (Number(a.Fields.GetValueOrDefault(SystemParts.CreatedAt)) ?? double.MinValue)
                .CompareTo(Number(b.Fields.GetValueOrDefault(SystemParts.CreatedAt)) ?? double.MinValue),
            "id" => (a, b) => string.CompareOrdinal(a.Id, b.Id),
            "send-backs" => (a, b) => Backs(context, a).CompareTo(Backs(context, b)),
            _ => throw new ArgumentException($"Unknown order key '{key.Name}'.", nameof(key)),
        };
        Comparison<ItemSnapshot> compare = key.Descending ? (a, b) => ascending(b, a) : ascending;
        return compare;
    }

    private static int UnsetLast(double? a, double? b) =>
        a is null || b is null ? (a is null ? 1 : 0).CompareTo(b is null ? 1 : 0) : a.Value.CompareTo(b.Value);

    private static int Backs(OrderContext context, ItemSnapshot item) => context.SendBacks?.GetValueOrDefault(item.Id) ?? 0;

    // A lease counts as live until its expiry; a held item with no readable expiry counts as live.
    private static bool Held(ItemSnapshot item, string actor, DateTimeOffset now)
    {
        var holder = item.Fields.GetValueOrDefault(LeaseFields.ClaimedBy) as string;
        var held = holder is { Length: > 0 } && holder == actor && !Expired(item, now);
        return held;
    }

    private static bool Expired(ItemSnapshot item, DateTimeOffset now) =>
        item.Fields.GetValueOrDefault(LeaseFields.Expires) is string text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires)
        && expires <= now;

    private static double? Number(object? value) =>
        value is long or int or double or short or byte or float or decimal ? Convert.ToDouble(value, CultureInfo.InvariantCulture) : null;

    private static async Task<double?> Resolve(ItemSnapshot item, ItemReads reads, CancellationToken ct)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { item.Id };
        var current = item;
        while (current.Fields.GetValueOrDefault(HierarchyFields.Parent) is string parent && parent.Length > 0)
        {
            if (!visited.Add(parent)) return null;
            var fetched = await reads.Fetch(parent, ct);
            if (!fetched.IsOk || fetched.Value is null) return null;
            current = fetched.Value;
        }
        return OwnPriority(current);
    }
}
