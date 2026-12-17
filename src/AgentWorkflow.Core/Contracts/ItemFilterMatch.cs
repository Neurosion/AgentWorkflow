using System.Collections;
using System.Globalization;

namespace AgentWorkflow.Core.Contracts;

// Shared by both stores so Find means the same thing everywhere.
public static class ItemFilterMatch
{
    public static IReadOnlyList<ItemSnapshot> Select(IEnumerable<ItemSnapshot> items, ItemFilter filter) =>
        items.Where(i => Matches(i, filter)).OrderBy(i => i.Id, StringComparer.Ordinal).ToList();

    public static bool Matches(ItemSnapshot item, ItemFilter filter) =>
        (filter.States is not { Count: > 0 } || filter.States.Contains(item.State))
        && (filter.Fields is null || filter.Fields.All(kv => item.Fields.TryGetValue(kv.Key, out var v) && ValueEquals(v, kv.Value)))
        && (filter.Present is null || filter.Present.All(name => item.Fields.TryGetValue(name, out var v) && v is not null and not ""));

    private static bool ValueEquals(object? a, object? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (IsNumber(a) && IsNumber(b))
            return Convert.ToDecimal(a, CultureInfo.InvariantCulture) == Convert.ToDecimal(b, CultureInfo.InvariantCulture);
        if (a is string || b is string) return Equals(a, b);
        if (a is IEnumerable ea && b is IEnumerable eb) return SequenceEquals(ea.Cast<object?>().ToList(), eb.Cast<object?>().ToList());
        return Equals(a, b);
    }

    private static bool SequenceEquals(List<object?> a, List<object?> b) =>
        a.Count == b.Count && a.Zip(b).All(p => ValueEquals(p.First, p.Second));

    private static bool IsNumber(object o) => o is long or int or short or sbyte or byte or ushort or uint or ulong or double or float or decimal;
}
