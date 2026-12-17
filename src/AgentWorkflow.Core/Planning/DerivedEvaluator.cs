using System.Globalization;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

public static class DerivedEvaluator
{
    // Names of the rules that hold for `item`, in file order, without repeats. Reads children from `index` only when a rule needs them.
    public static async Task<IReadOnlyList<string>> Names(
        IReadOnlyList<DerivedRule> rules, ItemSnapshot item, IItemIndex? index, IClock clock, CancellationToken ct = default)
    {
        IReadOnlyList<ItemSnapshot>? kids = null;
        var names = new List<string>();
        foreach (var rule in rules)
        {
            if (rule.State is not null && rule.State != item.State) continue;
            var holds = true;
            foreach (var c in rule.When)
            {
                if (c is DerivedChildren && kids is null)
                    kids = index is null ? [] : await index.Find(new ItemFilter(Fields: new Dictionary<string, object?> { [HierarchyFields.Parent] = item.Id }), ct);
                if (!Holds(c, item, kids ?? [], clock)) { holds = false; break; }
            }
            if (holds && !names.Contains(rule.Name, StringComparer.Ordinal)) names.Add(rule.Name);
        }
        return names;
    }

    private static bool Holds(DerivedCondition c, ItemSnapshot item, IReadOnlyList<ItemSnapshot> kids, IClock clock) => c switch
    {
        DerivedLease l => Live(item, clock) == l.Held,
        DerivedActivity a => item.Read<Activities>() is { IsOk: true, Value: { } acts }
            && acts.Items.LastOrDefault(x => x.Kind == a.Kind) is { } latest
            && (a.Outcome is null || latest.Outcome == a.Outcome)
            && !(a.UnresolvedOnly && latest.IsResolved),
        DerivedChildren k => Children(k, kids),
        _ => false,
    };

    private static bool Children(DerivedChildren k, IReadOnlyList<ItemSnapshot> all)
    {
        var kids = all.Where(x => x.Fields.TryGetValue(HierarchyFields.Type, out var t) && t is string s && k.Types.Contains(s)).ToList();
        if (kids.Count < k.Min) return false;
        return k.Op switch
        {
            "all-in" => kids.All(x => k.States.Contains(x.State)),
            "any-in" => kids.Any(x => k.States.Contains(x.State)),
            _ => !kids.Any(x => k.States.Contains(x.State)),
        };
    }

    private static bool Live(ItemSnapshot item, IClock clock) =>
        item.Fields.GetValueOrDefault(LeaseFields.ClaimedBy) is string { Length: > 0 }
        && item.Fields.GetValueOrDefault(LeaseFields.Expires) is string raw
        && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expires)
        && expires > clock.UtcNow;
}
