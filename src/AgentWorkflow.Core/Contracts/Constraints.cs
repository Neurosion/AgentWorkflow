using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentWorkflow.Core.Contracts;

// One mechanism for "this item may not look like that": a named predicate over a part value (or, for `unique: items`, over
// the item set) with a violation code and message. The same Check runs
//   - on write: Planner checks every changed item's post-state against its type's constraints;
//   - at transition time: a guard `holds: {...}` lowers to the `part-holds` command, which calls Check;
//   - at review time: review-valid checks the covered part's constraints;
//   - over stored items: Constraints.Audit (load of an existing store).
// Sources: type `holds:` entries (predicate `holds`, a JSON Schema over the item's parts), part `aw-unique` / `aw-unique-across`
// / `aw-key`, and `links:` rules.

public enum FacetKind { Text, Number, Flag, List, Map }

// What a part looks like to a link constraint.
public sealed record FacetShape(FacetKind Kind, IReadOnlyDictionary<string, FacetKind>? Elements = null);

public sealed record Constraint(string Facet, string Predicate, object? Arg, string Code, string Message, IReadOnlyList<string>? States = null);

// One failure of a value against a JSON Schema: the instance path (JSON pointer), the failing keyword, the keyword's location
// in the schema (JSON pointer) and the evaluator's own message.
public sealed record SchemaFailure(string Path, string Keyword, string KeywordLocation, string Message);

// The JSON Schema 2020-12 evaluator: (value, schema) -> failures, empty when the value fits. The loader supplies it.
public delegate IReadOnlyList<SchemaFailure> SchemaEvaluator(object? value, object schema);

// Constraints per item type. Types without an entry have none. Evaluate checks `holds` constraints; without it they are refused.
public sealed record ConstraintSet(IReadOnlyDictionary<string, IReadOnlyList<Constraint>> ByType, SchemaEvaluator? Evaluate = null)
{
    public static ConstraintSet Empty { get; } = new(new Dictionary<string, IReadOnlyList<Constraint>>());

    public IReadOnlyList<Constraint> For(string? type) =>
        type is not null && ByType.TryGetValue(type, out var list) ? list : [];
}

public static class Predicates
{
    public const string Min = "min";
    public const string Max = "max";
    public const string Unique = "unique";

    // A JSON Schema over the item's parts. Arg: {schema, parts: {<name>: {title?, messages?, link?}}}.
    public const string Holds = "holds";

    // Relational predicates, valid only on a link kind (`links.<kind>`): the item's type, the targets' types, no cycle through the kind.
    public const string Sources = "sources";
    public const string Targets = "targets";
    public const string Acyclic = "acyclic";

    public static readonly IReadOnlyList<string> Link = [Sources, Targets, Acyclic];

    // Walk bound for `acyclic`: a graph that is not exhausted within it is refused too.
    public const int CycleWalkBound = 1000;

    // The comparisons other checks share (child-guard min, iteration caps, cascade cap).
    public static bool AtLeast(double measured, double n) => measured >= n;

    public static bool AtMost(double measured, double n) => measured <= n;
}

public static class Constraints
{
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    // Fills the default code. A `holds` constraint without a code gets one per failure (HoldsCode).
    public static Constraint Make(string facet, string predicate, object? arg, string? code = null, string? message = null, IReadOnlyList<string>? states = null) =>
        new(facet, predicate, arg, code ?? DefaultCode(facet, predicate), message ?? "", states);

    public static string DefaultCode(string facet, string predicate)
    {
        var name = facet.Replace('.', '-');
        return predicate switch
        {
            Predicates.Min => $"too-few-{name}",
            Predicates.Max => $"too-many-{name}",
            Predicates.Holds => "",
            Predicates.Sources => "link-source-type",
            Predicates.Targets => "link-target-type",
            Predicates.Acyclic => "link-cycle",
            _ => $"{name}-not-unique",
        };
    }

    // The default code of a failing JSON Schema keyword on a part.
    public static string HoldsCode(string keyword, string part) => keyword switch
    {
        "minItems" or "minLength" or "minimum" or "exclusiveMinimum" or "minProperties" or "minContains" => $"too-few-{part}",
        "maxItems" or "maxLength" or "maximum" or "exclusiveMaximum" or "maxProperties" or "maxContains" => $"too-many-{part}",
        "required" => $"missing-{part}",
        "pattern" => $"{part}-pattern",
        "enum" or "const" => $"{part}-not-allowed",
        "uniqueItems" => $"{part}-not-unique",
        _ => "invalid-part",
    };

    // ---- load-time check of a link rule against the links shape ----

    public static Violation? Declare(Constraint c, FacetShape shape)
    {
        var at = $"{c.Facet}.{c.Predicate}";
        if (Predicates.Link.Contains(c.Predicate))
        {
            if (shape.Kind != FacetKind.Map || !c.Facet.StartsWith(Relations.Key + ".", StringComparison.Ordinal))
                return Bad(at, $"'{c.Predicate}' applies to a link kind: {Relations.Key}.<kind>");
            if (c.Predicate == Predicates.Acyclic) return c.Arg is true ? null : Bad(at, "expected true");
            return c.Arg is IEnumerable<object?> types && types.Any() && types.All(v => v is string) ? null : Bad(at, "expected a non-empty list of item types");
        }
        return c.Predicate switch
        {
            Predicates.Min or Predicates.Max => TryNumber(c.Arg, out var n) && n >= 0 ? null : Bad(at, "expected 0 or more"),
            Predicates.Unique => c.Arg is true or "items" ? null : Bad(at, "expected true or items"),
            Predicates.Holds => c.Arg is IReadOnlyDictionary<string, object?> m && m.GetValueOrDefault("schema") is not null ? null : Bad(at, "expected a schema"),
            _ => Bad(at, $"unknown predicate '{c.Predicate}'"),
        };
    }

    private static Violation Bad(string at, string why) => new("invalid-constraint", $"{at}: {why}");

    // ---- the checker ----

    public static async Task<Violation?> CheckAll(IEnumerable<Constraint> constraints, ItemSnapshot item, IItemIndex? index = null, CancellationToken ct = default, SchemaEvaluator? evaluate = null)
    {
        foreach (var c in constraints)
            if (await Check(c, item, index, ct, evaluate) is { } v) return v;
        return null;
    }

    // Null = holds. A constraint limited to states does not apply to an item in another state.
    public static async Task<Violation?> Check(Constraint c, ItemSnapshot item, IItemIndex? index = null, CancellationToken ct = default, SchemaEvaluator? evaluate = null)
    {
        if (c.States is { } states && !states.Contains(item.State)) return null;
        try
        {
            if (c.Predicate == Predicates.Holds) return HoldsCheck(c, item, evaluate);
            var value = Resolve(item.Fields, c.Facet);
            switch (c.Predicate)
            {
                case Predicates.Min:
                    return Predicates.AtLeast(Measure(value), Number(c.Arg)) ? null : Fail(c, $"'{c.Facet}' needs at least {Show(c.Arg)}, has {Show(Measure(value))}.");
                case Predicates.Max:
                    return Predicates.AtMost(Measure(value), Number(c.Arg)) ? null : Fail(c, $"'{c.Facet}' allows at most {Show(c.Arg)}, has {Show(Measure(value))}.");
                case Predicates.Unique when c.Arg is "items":
                    return await UniqueAcrossItems(c, item, value, index, ct);
                case Predicates.Unique:
                    {
                        var seen = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var s in Scalars(value))
                            if (!seen.Add(Text(s))) return Fail(c, $"'{c.Facet}' value '{Text(s)}' is used twice.");
                        return null;
                    }
                case Predicates.Sources:
                    return LinkSources(c, item, value);
                case Predicates.Targets:
                    return await LinkTargets(c, value, index, ct);
                case Predicates.Acyclic:
                    return await LinkCycle(c, item, value, index, ct);
                default:
                    return new Violation("invalid-constraint", $"Unknown predicate '{c.Predicate}'.");
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return new Violation("pattern-timeout", $"'{c.Facet}' pattern did not finish in {RegexTimeout.TotalMilliseconds} ms.");
        }
    }

    // ---- holds: a JSON Schema over the item's parts ----

    // The first failure decides: its part is the first instance-path segment (for `required`, the first missing name), its code
    // the constraint's or HoldsCode, its message the constraint's, else the part's aw-message for the keyword, else HoldsText.
    private static Violation? HoldsCheck(Constraint c, ItemSnapshot item, SchemaEvaluator? evaluate)
    {
        if (evaluate is null) return new Violation("invalid-constraint", $"'{c.Facet}': no JSON Schema evaluator to check holds with.");
        var arg = c.Arg as IReadOnlyDictionary<string, object?>;
        var schema = arg?.GetValueOrDefault("schema");
        if (schema is null) return new Violation("invalid-constraint", $"'{c.Facet}': holds has no schema.");
        var parts = arg!.GetValueOrDefault("parts") as IReadOnlyDictionary<string, object?> ?? new Dictionary<string, object?>();
        var bag = Bag(item.Fields, parts);
        var failures = evaluate(bag, schema);
        if (failures.Count == 0) return null;
        var first = failures.FirstOrDefault(f => HoldsCode(f.Keyword, "x") != "invalid-part") ?? failures[0];
        var part = PartOf(first, bag, schema) ?? c.Facet;
        var info = parts.GetValueOrDefault(part) as IReadOnlyDictionary<string, object?>;
        var code = c.Code.Length > 0 ? c.Code : HoldsCode(first.Keyword, part);
        if (c.Message.Length > 0) return new Violation(code, c.Message);
        if ((info?.GetValueOrDefault("messages") as IReadOnlyDictionary<string, object?>)?.GetValueOrDefault(first.Keyword) is string own)
            return new Violation(code, own);
        var title = info?.GetValueOrDefault("title") as string ?? part;
        return new Violation(code, HoldsText(first, title, KeywordValue(schema, first.KeywordLocation)));
    }

    // The item's parts by name. A link part reads its entry in the `links` map; an absent part is left out.
    public static IReadOnlyDictionary<string, object?> Bag(IReadOnlyDictionary<string, object?> fields, IReadOnlyDictionary<string, object?> parts)
    {
        var bag = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, raw) in fields)
            if (raw is not null) bag[name] = raw;
        foreach (var (name, spec) in parts)
        {
            var info = spec as IReadOnlyDictionary<string, object?>;
            if (info?.GetValueOrDefault("link") is not string kind) continue;
            var targets = Relations.Decode(fields.GetValueOrDefault(Relations.Key)) is { IsOk: true } r ? r.Value!.Targets(kind) : [];
            object? value = targets.Count == 0 ? null : targets.Cast<object?>().ToList();
            if (value is null) bag.Remove(name);
            else bag[name] = value;
        }
        return bag;
    }

    private static string? PartOf(SchemaFailure f, IReadOnlyDictionary<string, object?> bag, object schema)
    {
        var path = Segments(f.Path);
        if (path.Count > 0) return path[0];
        if (f.Keyword != "required") return null;
        return KeywordValue(schema, f.KeywordLocation) is IEnumerable names and not string
            ? names.Cast<object?>().OfType<string>().FirstOrDefault(n => !bag.ContainsKey(n))
            : null;
    }

    // The keyword's value in the schema, found by its location (a JSON pointer, optionally behind '#').
    private static object? KeywordValue(object schema, string location)
    {
        object? node = schema;
        foreach (var seg in Segments(location))
            node = node switch
            {
                IReadOnlyDictionary<string, object?> m => m.GetValueOrDefault(seg),
                IDictionary d => d.Contains(seg) ? d[seg] : null,
                IList l when int.TryParse(seg, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < l.Count => l[i],
                IEnumerable<object?> e when int.TryParse(seg, NumberStyles.None, CultureInfo.InvariantCulture, out var i) => e.ElementAtOrDefault(i),
                _ => null,
            };
        return node;
    }

    private static List<string> Segments(string pointer)
    {
        var at = pointer.IndexOf('#');
        if (at >= 0) pointer = pointer[(at + 1)..];
        return [.. pointer.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => Uri.UnescapeDataString(p).Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal))];
    }

    // The engine's wording of a failing keyword, from the part title and the keyword's value.
    public static string HoldsText(SchemaFailure f, string title, object? n) => f.Keyword switch
    {
        "minItems" or "minProperties" or "minContains" => $"{title}: at least {Text(n)} required.",
        "maxItems" or "maxProperties" or "maxContains" => $"{title}: at most {Text(n)} allowed.",
        "minLength" => $"{title}: at least {Text(n)} characters required.",
        "maxLength" => $"{title}: at most {Text(n)} characters allowed.",
        "minimum" => $"{title}: must be at least {Text(n)}.",
        "exclusiveMinimum" => $"{title}: must be more than {Text(n)}.",
        "maximum" => $"{title}: must be at most {Text(n)}.",
        "exclusiveMaximum" => $"{title}: must be less than {Text(n)}.",
        "required" => $"{title}: required.",
        "pattern" => $"{title}: does not match {Text(n)}.",
        "enum" or "const" => $"{title}: value not allowed.",
        "uniqueItems" => $"{title}: an entry is repeated.",
        _ => f.Message.Length > 0 ? $"{title}: {f.Message}" : $"{title}: does not fit its schema ({f.Keyword}).",
    };

    private static string? TypeOf(ItemSnapshot i) => i.Fields.TryGetValue(HierarchyFields.Type, out var t) ? t as string : null;

    private static Violation? LinkSources(Constraint c, ItemSnapshot item, object? value)
    {
        if (Targets(value).Count == 0) return null;
        var allowed = ((IEnumerable<object?>)c.Arg!).Select(Text).ToList();
        return TypeOf(item) is { } t && allowed.Contains(t) ? null : Fail(c, $"'{c.Facet}' cannot start from a '{TypeOf(item) ?? "untyped"}' item; allowed: {string.Join(", ", allowed)}.");
    }

    private static async Task<Violation?> LinkTargets(Constraint c, object? value, IItemIndex? index, CancellationToken ct)
    {
        var ids = Targets(value);
        if (ids.Count == 0) return null;
        if (index is null) return new Violation("no-item-index", "Link 'targets' needs an item index; the context has none.");
        var allowed = ((IEnumerable<object?>)c.Arg!).Select(Text).ToList();
        var reads = new ItemReads(index);
        foreach (var id in ids)
        {
            var fetched = await reads.Fetch(id, ct);
            if (!fetched.IsOk) return fetched.Violation;
            if (fetched.Value is { } target && !(TypeOf(target) is { } t && allowed.Contains(t)))
                return Fail(c, $"'{c.Facet}' cannot point at '{id}' (a '{TypeOf(target) ?? "untyped"}' item); allowed: {string.Join(", ", allowed)}.");
        }
        return null;
    }

    // Walks the kind from the item's targets; reaching the item again, or not finishing within the bound, is refused.
    private static async Task<Violation?> LinkCycle(Constraint c, ItemSnapshot item, object? value, IItemIndex? index, CancellationToken ct)
    {
        var start = Targets(value);
        if (start.Count == 0) return null;
        if (index is null) return new Violation("no-item-index", "Link 'acyclic' needs an item index; the context has none.");
        var kind = c.Facet[(c.Facet.IndexOf('.') + 1)..];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(start);
        var reads = new ItemReads(index);
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (id == item.Id) return Fail(c, $"'{c.Facet}' would make {item.Id} reach itself.");
            if (!seen.Add(id)) continue;
            if (seen.Count > Predicates.CycleWalkBound) return Fail(c, $"'{c.Facet}' walk passed {Predicates.CycleWalkBound} items; refused.");
            var fetched = await reads.Fetch(id, ct);
            if (!fetched.IsOk) return fetched.Violation;
            if (fetched.Value is { } next)
                foreach (var t in Targets(Resolve(next.Fields, c.Facet))) queue.Enqueue(t);
        }
        return null;
    }

    private static List<string> Targets(object? v) => Scalars(v).Select(Text).ToList();

    private static async Task<Violation?> UniqueAcrossItems(Constraint c, ItemSnapshot item, object? value, IItemIndex? index, CancellationToken ct)
    {
        if (index is null) return new Violation("no-item-index", "Constraint 'unique: items' needs an item index; the context has none.");
        var mine = Scalars(value).Select(Text).ToHashSet(StringComparer.Ordinal);
        if (mine.Count == 0) return null;
        var filter = item.Fields.TryGetValue(HierarchyFields.Type, out var type) && type is not null
            ? new ItemFilter(Fields: new Dictionary<string, object?> { [HierarchyFields.Type] = type })
            : new ItemFilter();
        foreach (var other in await index.Find(filter, ct))
        {
            if (other.Id == item.Id) continue;
            if (Scalars(Resolve(other.Fields, c.Facet)).Select(Text).FirstOrDefault(mine.Contains) is { } clash)
                return Fail(c, $"'{c.Facet}' value '{clash}' is already used by {other.Id}.");
        }
        return null;
    }

    // Every violation of the stored items against their types' constraints: the load-time audit of an existing store.
    // One listing: the link and unique checks read that snapshot, not the store (each would otherwise list it again per item).
    public static async Task<IReadOnlyList<(string ItemId, Violation Violation)>> Audit(ConstraintSet set, IItemIndex index, CancellationToken ct = default)
    {
        var found = new List<(string, Violation)>();
        var items = await index.Find(new ItemFilter(), ct);
        var snapshot = new SnapshotIndex(items);
        foreach (var item in items)
        {
            var type = item.Fields.TryGetValue(HierarchyFields.Type, out var t) ? t as string : null;
            foreach (var c in set.For(type))
                if (await Check(c, item, snapshot, ct, set.Evaluate) is { } v) found.Add((item.Id, v));
        }
        return found;
    }

    private sealed class SnapshotIndex(IReadOnlyList<ItemSnapshot> items) : IItemIndex
    {
        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) =>
            Task.FromResult(ItemFilterMatch.Select(items, filter));
    }

    private static Violation Fail(Constraint c, string defaultMessage) => new(c.Code, c.Message.Length > 0 ? c.Message : defaultMessage);

    // ---- tree form (command inputs carry constraints as plain trees) ----

    public static object ToTree(Constraint c) =>
        new Dictionary<string, object?>
        {
            ["facet"] = c.Facet,
            ["predicate"] = c.Predicate,
            ["arg"] = c.Arg,
            ["code"] = c.Code,
            ["message"] = c.Message,
            ["in"] = c.States?.Cast<object?>().ToList(),
        };

    public static Constraint? FromTree(object? tree)
    {
        if (tree is not IReadOnlyDictionary<string, object?> m) return null;
        object? Get(string k) => m.GetValueOrDefault(k);
        if (Get("facet") is not string facet || Get("predicate") is not string predicate || Get("code") is not string code) return null;
        var states = Get("in") is IEnumerable<object?> list ? list.OfType<string>().ToList() : null;
        return new Constraint(facet, predicate, Get("arg"), code, Get("message") as string ?? "", states);
    }

    // ---- values ----

    // `facet` or `facet.element`: the element form reads that field of every entry of a list facet.
    private static object? Resolve(IReadOnlyDictionary<string, object?> fields, string facet)
    {
        var dot = facet.IndexOf('.');
        if (dot < 0) return fields.GetValueOrDefault(facet);
        var list = fields.GetValueOrDefault(facet[..dot]);
        var element = facet[(dot + 1)..];
        if (facet[..dot] == Relations.Key)
            return list is IReadOnlyDictionary<string, object?> rm ? rm.GetValueOrDefault(element) : list is IDictionary dm && dm.Contains(element) ? dm[element] : null;
        if (list is not IEnumerable entries || list is string) return null;
        return entries.Cast<object?>().Select(e => e is IDictionary d && d.Contains(element) ? d[element] : e is IReadOnlyDictionary<string, object?> r ? r.GetValueOrDefault(element) : null).ToList();
    }

    private static double Measure(object? v) => v switch
    {
        null => 0,
        string s => s.Length,
        long l => l,
        int i => i,
        double d => d,
        ICollection c => c.Count,
        IReadOnlyCollection<object?> rc => rc.Count,
        IEnumerable e => e.Cast<object?>().Count(),
        _ => 0,
    };

    private static IEnumerable<object?> Scalars(object? v) => v switch
    {
        null => [],
        string s => [s],
        IEnumerable e => e.Cast<object?>().Where(x => x is not null and not IDictionary),
        _ => [v],
    };

    private static string Text(object? v) => v switch
    {
        string s => s,
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v?.ToString() ?? "",
    };

    private static bool TryNumber(object? v, out double n)
    {
        n = 0;
        if (v is long or int or double or float or decimal)
        {
            n = Convert.ToDouble(v, CultureInfo.InvariantCulture);
            return true;
        }
        return false;
    }

    private static double Number(object? v) => Convert.ToDouble(v, CultureInfo.InvariantCulture);

    private static string Show(object? v) => v is double d ? d.ToString("0.###", CultureInfo.InvariantCulture) : Text(v);
}

// The shape link rules are declared against.
public static class FacetShapes
{
    public static FacetShape Links { get; } = new(FacetKind.Map);
}
