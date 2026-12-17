namespace AgentWorkflow.Core.Contracts;

// Facet: append-only transition log. Enables entry counting, `to: return` and bounce caps.
// Counted = false for a loop (From == To) or a `return` move: neither is a real entry for caps.
// Changes: per part marked `aw-history`, what the move changed (null when it changed none).
// Actor is the role that acted. ActorName is the caller's identity ("" for a system move). Stage is the state a review sent the item
// back from ("" when the move was not a send-back), written with the move so readers need not infer it.
public sealed record LogEntry(string Action, string From, string To, string Actor, long At, bool Counted = true, string ActorName = "", string Stage = "",
    IReadOnlyDictionary<string, PartChange>? Changes = null);

// What one move changed in one part: Added/Removed entries for a list part, Value (the new value) otherwise.
public sealed record PartChange(IReadOnlyList<object?>? Added = null, IReadOnlyList<object?>? Removed = null, object? Value = null)
{
    // The change from `before` to `after`: entries gained and lost when either is a list, else the new value. Null when nothing changed
    // (or the part was cleared).
    public static PartChange? Between(object? before, object? after)
    {
        if (IsList(before) || IsList(after))
        {
            var (old, now) = (Entries(before), Entries(after));
            var added = now.Where(n => !old.Any(o => Same(o, n))).ToList();
            var removed = old.Where(o => !now.Any(n => Same(o, n))).ToList();
            return added.Count == 0 && removed.Count == 0 ? null : new PartChange(added.Count > 0 ? added : null, removed.Count > 0 ? removed : null);
        }
        return after is null || Same(before, after) ? null : new PartChange(Value: after);
    }

    private static bool IsMap(object? o) => o is IReadOnlyDictionary<string, object?>;

    private static bool IsList(object? o) => o is System.Collections.IEnumerable and not string && !IsMap(o);

    private static List<object?> Entries(object? o) => IsList(o) ? ((System.Collections.IEnumerable)o!).Cast<object?>().ToList() : [];

    private static bool IsNumber(object? o) => o is long or int or double or short or byte or float or decimal or uint or ulong or ushort or sbyte;

    private static bool Same(object? a, object? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (IsNumber(a) && IsNumber(b)) return Convert.ToDouble(a, System.Globalization.CultureInfo.InvariantCulture) == Convert.ToDouble(b, System.Globalization.CultureInfo.InvariantCulture);
        if (a is IReadOnlyDictionary<string, object?> x && b is IReadOnlyDictionary<string, object?> y)
            return x.Count == y.Count && x.All(e => y.TryGetValue(e.Key, out var other) && Same(e.Value, other));
        if (IsList(a) && IsList(b))
        {
            var (l, r) = (Entries(a), Entries(b));
            return l.Count == r.Count && l.Zip(r).All(p => Same(p.First, p.Second));
        }
        return Equals(a, b);
    }
}

// Names the engine and the log commands share.
public static class LogNames
{
    // `to: return` lowers to a command of this name. The engine stamps a move that runs it as not counted (a return is not a real entry).
    public const string Return = "return";

    // Item field set by the entering action's `return-to`; the next `return` lands there once and clears it.
    public const string ReturnTo = "return-to";
}

public sealed record TransitionLog(IReadOnlyList<LogEntry> Entries) : IItemFacet<TransitionLog>
{
    public static string Key => "log";

    public static TransitionLog Empty { get; } = new([]);

    public TransitionLog Append(LogEntry entry) => new([.. Entries, entry]);

    // Real entries into `state` since the item last entered any `resetOn` state.
    public int Entered(string state, IReadOnlyCollection<string>? resetOn = null)
    {
        var start = resetOn is { Count: > 0 } ? Entries.ToList().FindLastIndex(e => resetOn.Contains(e.To)) + 1 : 0;
        return Entries.Skip(start).Count(e => e.Counted && e.To == state);
    }

    // The state the item was in before it last entered its current one; null if never moved. A self loop is not an entry, so it is skipped.
    public string? Origin() => Entries.LastOrDefault(e => e.From != e.To)?.From;

    public static object? Encode(TransitionLog value) =>
        value.Entries.Select(e =>
        {
            var map = Optional(Optional(new Dictionary<string, object?>
            {
                ["action"] = e.Action,
                ["from"] = e.From,
                ["to"] = e.To,
                ["actor"] = e.Actor,
                ["at"] = e.At,
                ["counted"] = e.Counted,
            }, "actor-name", e.ActorName), "stage", e.Stage);
            if (e.Changes is { Count: > 0 }) map["changes"] = e.Changes.ToDictionary(c => c.Key, c => EncodeChange(c.Value));
            return (object?)map;
        }).ToList();

    private static object? EncodeChange(PartChange c)
    {
        var map = new Dictionary<string, object?>();
        if (c.Added is { Count: > 0 }) map["added"] = c.Added.ToList();
        if (c.Removed is { Count: > 0 }) map["removed"] = c.Removed.ToList();
        if (c.Value is not null) map["value"] = c.Value;
        return map;
    }

    private static IReadOnlyDictionary<string, PartChange>? DecodeChanges(object? tree)
    {
        if (tree is not IReadOnlyDictionary<string, object?> parts) return null;
        var result = new Dictionary<string, PartChange>(StringComparer.Ordinal);
        foreach (var (part, change) in parts)
        {
            if (change is not IReadOnlyDictionary<string, object?> c) continue;
            result[part] = new PartChange(EntryList(c.GetValueOrDefault("added")), EntryList(c.GetValueOrDefault("removed")), c.GetValueOrDefault("value"));
        }
        return result.Count == 0 ? null : result;
    }

    private static IReadOnlyList<object?>? EntryList(object? tree) => tree is IEnumerable<object?> l ? [.. l] : null;

    public static Outcome<TransitionLog> Decode(object? tree)
    {
        if (tree is null) return new Outcome<TransitionLog>.Ok(Empty);
        if (tree is not IEnumerable<object?> list || tree is string)
            return Outcome<TransitionLog>.Fail("invalid-facet", $"'{Key}' must be a list.");
        var entries = new List<LogEntry>();
        foreach (var item in list)
        {
            if (item is not IReadOnlyDictionary<string, object?> m
                || !Text(m, "action", out var action) || !Text(m, "from", out var from)
                || !Text(m, "to", out var to) || !Text(m, "actor", out var actor)
                || !m.TryGetValue("at", out var at) || at is not (long or int))
                return Outcome<TransitionLog>.Fail("invalid-facet", $"'{Key}' entry is malformed.");
            // Absent => counted (older entries).
            entries.Add(new LogEntry(
                action, from, to, actor, Convert.ToInt64(at), !(m.TryGetValue("counted", out var c) && c is false),
                m.TryGetValue("actor-name", out var n) && n is string name ? name : "",
                m.TryGetValue("stage", out var g) && g is string stage ? stage : "",
                DecodeChanges(m.GetValueOrDefault("changes"))));
        }
        return new Outcome<TransitionLog>.Ok(new TransitionLog(entries));
    }

    private static Dictionary<string, object?> Optional(Dictionary<string, object?> map, string key, string value)
    {
        if (value.Length > 0) map[key] = value;
        return map;
    }

    private static bool Text(IReadOnlyDictionary<string, object?> m, string key, out string value)
    {
        value = m.TryGetValue(key, out var v) && v is string s ? s : "";
        return v is string;
    }
}
