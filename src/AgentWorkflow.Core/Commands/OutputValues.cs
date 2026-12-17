using System.Collections;
using System.Globalization;

namespace AgentWorkflow.Core.Commands;

// Shape adapters for loosely typed values (YAML/JSON/bag): maps, lists, numbers. None throw.
internal static class OutputValues
{
    public static bool IsNumber(object? o) => o is long or int or double or short or byte or float or decimal or uint or ulong or ushort or sbyte;

    public static bool IsInteger(object? o) =>
        o is long or int or short or byte or uint or ulong or ushort or sbyte
        || (o is double d && double.IsFinite(d) && d == Math.Floor(d))
        || (o is float f && float.IsFinite(f) && f == MathF.Floor(f))
        || (o is decimal m && m == decimal.Truncate(m));

    public static double Num(object o) => Convert.ToDouble(o, CultureInfo.InvariantCulture);

    public static bool IsMap(object? o) => o is IReadOnlyDictionary<string, object?> or IDictionary<string, object?> or IDictionary;

    public static bool IsList(object? o) => o is IEnumerable and not string && !IsMap(o);

    public static IReadOnlyList<KeyValuePair<string, object?>>? Map(object? o) => o switch
    {
        IReadOnlyDictionary<string, object?> r => r.ToList(),
        IDictionary<string, object?> d => d.ToList(),
        IDictionary n => n.Cast<DictionaryEntry>().Select(e => new KeyValuePair<string, object?>(Convert.ToString(e.Key, CultureInfo.InvariantCulture) ?? "", e.Value)).ToList(),
        _ => null,
    };

    public static bool TryGet(object? map, string key, out object? value)
    {
        value = null;
        var entries = Map(map);
        if (entries is null) return false;
        foreach (var e in entries)
        {
            if (e.Key != key) continue;
            value = e.Value;
            return true;
        }
        return false;
    }

    public static List<object?>? List(object? o) => IsList(o) ? ((IEnumerable)o!).Cast<object?>().ToList() : null;

    public static string Text(object? o) => Convert.ToString(o, CultureInfo.InvariantCulture) ?? "";

    // List of items, or a comma-separated string. Null when neither.
    public static List<string>? Names(object? o)
    {
        if (o is string s)
            return s.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        return List(o)?.Select(Text).ToList();
    }

    public static bool Same(object? a, object? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (IsNumber(a) && IsNumber(b)) return Num(a) == Num(b);
        if (IsMap(a) && IsMap(b)) return SameMap(Map(a)!, Map(b)!);
        if (IsList(a) && IsList(b))
        {
            var (x, y) = (List(a)!, List(b)!);
            return x.Count == y.Count && x.Zip(y).All(p => Same(p.First, p.Second));
        }
        return Equals(a, b);
    }

    private static bool SameMap(IReadOnlyList<KeyValuePair<string, object?>> x, IReadOnlyList<KeyValuePair<string, object?>> y) =>
        x.Count == y.Count && x.All(e => y.Any(o => o.Key == e.Key && Same(e.Value, o.Value)));
}
