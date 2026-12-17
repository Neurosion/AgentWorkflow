using System.Collections.Concurrent;

namespace AgentWorkflow.Core.Contracts;

// A workflow part: a named piece of an item, defined by a JSON Schema 2020-12 document plus the aw- vocabulary
// (Commands/MetaSchemas/agentworkflow.json). The engine knows no part by name; the readers below turn each aw- keyword into data.
public sealed record PartDefinition(string Name, IReadOnlyDictionary<string, object?> Schema)
{
    public PartKey? Key => PartKey.Read(Schema);

    public PartMint? Mint => PartMint.Read(Schema);

    public PartEdit Edit => PartEdit.Read(Schema);

    public PartLink? Link => PartLink.Read(Schema);

    public PartHistory? History => PartHistory.Read(Schema);

    public PartUnique? Unique => PartUnique.Read(Schema);

    public PartUniqueAcross? UniqueAcross => PartUniqueAcross.Read(Schema);

    public PartMessage? Message => PartMessage.Read(Schema);

    public string? Title => Schema.GetValueOrDefault("title") as string;

    public bool IsArray => Schema.GetValueOrDefault("type") as string == "array";
}

// `aw-key: <prop>`: entries of an array of objects are identified by that property.
public sealed record PartKey(string Property)
{
    public const string Keyword = "aw-key";

    public static PartKey? Read(IReadOnlyDictionary<string, object?> schema) =>
        schema.GetValueOrDefault(Keyword) is string s ? new(s) : null;
}

// `aw-mint: {key, prefix, shorthand?}`: entries without a key get <prefix><n>; with shorthand, an input string s is {<shorthand>: s}.
public sealed record PartMint(string Key, string Prefix, string? Shorthand)
{
    public const string Keyword = "aw-mint";

    public static PartMint? Read(IReadOnlyDictionary<string, object?> schema) =>
        schema.GetValueOrDefault(Keyword) is IReadOnlyDictionary<string, object?> m && m.GetValueOrDefault("key") is string key && m.GetValueOrDefault("prefix") is string prefix
            ? new(key, prefix, m.GetValueOrDefault("shorthand") as string)
            : null;
}

// One generic edit operator: `set` (whole value), `concat`, `union` (append distinct), `except` (the current entries minus each given one)
// `upsert-by` a property, or `replace-by` a property (the given list becomes the part; a keyed entry must name a current one).
public sealed record PartOperator(string Name, string? UpsertBy = null, bool Existing = false)
{
    public const string Set = "set";
    public const string Concat = "concat";
    public const string Union = "union";
    public const string Except = "except";
    public const string Upsert = "upsert-by";
    public const string ReplaceBy = "replace-by";
}

// `aw-edit: {<mode>: <operator>}`: the edit modes the part offers. Mode names are author data. Absent: {replace: set}.
public sealed record PartEdit(IReadOnlyDictionary<string, PartOperator> Modes)
{
    public const string Keyword = "aw-edit";
    public const string DefaultMode = "replace";

    public static PartEdit Default { get; } = new(new Dictionary<string, PartOperator>(StringComparer.Ordinal) { [DefaultMode] = new(PartOperator.Set) });

    public static PartEdit Read(IReadOnlyDictionary<string, object?> schema)
    {
        if (schema.GetValueOrDefault(Keyword) is not IReadOnlyDictionary<string, object?> m) return Default;
        var modes = new Dictionary<string, PartOperator>(StringComparer.Ordinal);
        foreach (var (mode, op) in m)
            modes[mode] = op switch
            {
                string name => new PartOperator(name),
                IReadOnlyDictionary<string, object?> replace when replace.ContainsKey(PartOperator.ReplaceBy) => new PartOperator(PartOperator.ReplaceBy, replace.GetValueOrDefault(PartOperator.ReplaceBy) as string, replace.GetValueOrDefault("existing") is true),
                IReadOnlyDictionary<string, object?> upsert => new PartOperator(PartOperator.Upsert, upsert.GetValueOrDefault(PartOperator.Upsert) as string, upsert.GetValueOrDefault("existing") is true),
                _ => new PartOperator(PartOperator.Set),
            };
        return new(modes);
    }
}

// `aw-link: <kind>`: the values are ids of items this item links to by that kind.
public sealed record PartLink(string Kind)
{
    public const string Keyword = "aw-link";

    public static PartLink? Read(IReadOnlyDictionary<string, object?> schema) =>
        schema.GetValueOrDefault(Keyword) is string s ? new(s) : null;
}

// `aw-history: true`: the log entry of a move that changes the part records what it changed (added/removed for a list, the new value otherwise).
public sealed record PartHistory(bool Enabled)
{
    public const string Keyword = "aw-history";

    public static PartHistory? Read(IReadOnlyDictionary<string, object?> schema) =>
        schema.GetValueOrDefault(Keyword) is bool b ? new(b) : null;
}

// `aw-unique: [prop, ...]`: within one item, no two entries share a value of any listed property.
public sealed record PartUnique(IReadOnlyList<string> Properties)
{
    public const string Keyword = "aw-unique";

    public static PartUnique? Read(IReadOnlyDictionary<string, object?> schema) =>
        schema.GetValueOrDefault(Keyword) is System.Collections.IEnumerable e and not string
            ? new([.. e.Cast<object?>().OfType<string>()])
            : null;
}

// `aw-unique-across: type`: no two items of the same type hold the same value of the part.
public sealed record PartUniqueAcross(string Scope)
{
    public const string Keyword = "aw-unique-across";

    public static PartUniqueAcross? Read(IReadOnlyDictionary<string, object?> schema) =>
        schema.GetValueOrDefault(Keyword) is string s ? new(s) : null;
}

// `aw-message: {<keyword>: <text>}`: the violation message when a check of that JSON Schema keyword fails on the part.
public sealed record PartMessage(IReadOnlyDictionary<string, string> ByKeyword)
{
    public const string Keyword = "aw-message";

    public static PartMessage? Read(IReadOnlyDictionary<string, object?> schema) =>
        schema.GetValueOrDefault(Keyword) is IReadOnlyDictionary<string, object?> m
            ? new(m.Where(kv => kv.Value is string).ToDictionary(kv => kv.Key, kv => (string)kv.Value!, StringComparer.Ordinal))
            : null;
}

public static class PartVocabulary
{
    // Every aw- keyword and its reader. A test holds these names and the vocabulary metaschema's properties equal.
    public static readonly IReadOnlyDictionary<string, Func<IReadOnlyDictionary<string, object?>, object?>> Readers =
        new Dictionary<string, Func<IReadOnlyDictionary<string, object?>, object?>>(StringComparer.Ordinal)
        {
            [PartKey.Keyword] = PartKey.Read,
            [PartMint.Keyword] = PartMint.Read,
            [PartEdit.Keyword] = PartEdit.Read,
            [PartLink.Keyword] = PartLink.Read,
            [PartHistory.Keyword] = PartHistory.Read,
            [PartUnique.Keyword] = PartUnique.Read,
            [PartUniqueAcross.Keyword] = PartUniqueAcross.Read,
            [PartMessage.Keyword] = PartMessage.Read,
        };
}

// Fields the engine writes by protocol (identity, hierarchy, leases, the log, activities, returns, crash recovery). Never parts:
// a workflow may not declare them, and writing them needs no declaration.
public static class SystemParts
{
    public const string OriginOp = "origin-op";

    // {<part>: highest n ever held or minted for it}; a minted id is never reissued after its entry is dropped.
    public const string Minted = "minted";

    public static readonly IReadOnlySet<string> Names = new HashSet<string>(StringComparer.Ordinal)
    {
        "id", "state", "status", "token",
        HierarchyFields.Type, HierarchyFields.Parent, HierarchyFields.BlockedBy, HierarchyFields.Priority,
        LeaseFields.ClaimedBy, LeaseFields.Expires, LeaseFields.Assignee,
        LogNames.ReturnTo, TransitionLog.Key, Activities.Key, OriginOp, CreatedBy, CreatedAt, Minted,
    };

    public const string CreatedBy = "created-by";

    // Unix milliseconds the engine stamped when it created the item; a workflow never writes it.
    public const string CreatedAt = "created-at";
}

// The parts of one workflow: the root table, each type's refinements (combined with the root schema by allOf) and the `label` part.
// Check runs on every field a plan writes: a system field passes, an undeclared name is `undeclared-part`, a value that does not
// fit the (type-refined) schema is `invalid-part` with each problem as `$.<part>.path: reason`. A cleared field (null) passes.
// validate: the JSON Schema evaluator (value, schema) -> problems "$.path: reason"; the loader supplies it. Null checks names only.
public sealed class PartSet(
    IReadOnlyDictionary<string, PartDefinition> parts,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>>? refinements = null,
    string? label = null,
    Func<object?, IReadOnlyDictionary<string, object?>, IReadOnlyList<string>>? validate = null)
{
    private readonly ConcurrentDictionary<(string Type, string Part), IReadOnlyDictionary<string, object?>> _schemas = new();

    public static PartSet Empty { get; } = new(new Dictionary<string, PartDefinition>());

    public IReadOnlyDictionary<string, PartDefinition> Parts => parts;

    public string? Label => label;

    public bool Declares(string name) => parts.ContainsKey(name);

    public IReadOnlyDictionary<string, object?>? Refinement(string? type, string part) =>
        type is not null && refinements?.GetValueOrDefault(type)?.GetValueOrDefault(part) is { } r ? r : null;

    public Violation? Check(string? type, string name, object? value)
    {
        if (SystemParts.Names.Contains(name)) return null;
        if (!parts.TryGetValue(name, out var part))
            return new Violation("undeclared-part", $"'{name}' is not a declared part; declare it under parts:.", name);
        if (value is null || validate is null) return null;
        var problems = validate(value, _schemas.GetOrAdd((type ?? "", name), _ => Effective(type, part)));
        return problems.Count == 0
            ? null
            : new Violation("invalid-part", string.Join(" ", problems.Select(p => $"$.{name}{p[1..]}")), name);
    }

    // The root schema without its aw- keywords (they are data for the engine, not value rules), and the type's refinement beside it.
    public IReadOnlyDictionary<string, object?> Effective(string? type, PartDefinition part)
    {
        var root = part.Schema.Where(kv => !kv.Key.StartsWith("aw-", StringComparison.Ordinal)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        return Refinement(type, part.Name) is { } refined
            ? new Dictionary<string, object?>(StringComparer.Ordinal) { ["allOf"] = new List<object?> { root, refined } }
            : root;
    }

    // What a move may submit to write the part with this operator, derived from the part schema. The aw-mint key becomes optional
    // and, with a shorthand, an entry may be just the shorthand's value; upsert-by entries must carry the key. `set` takes the whole
    // value (the type's refinement applies); the other operators take a list of entries, judged as a whole only after the write.
    public IReadOnlyDictionary<string, object?> Input(string? type, PartDefinition part, PartOperator op)
    {
        var root = part.Schema.Where(kv => !kv.Key.StartsWith("aw-", StringComparison.Ordinal)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var entries = root.GetValueOrDefault("items") is IReadOnlyDictionary<string, object?> items ? Entry(items, part.Mint, op) : null;
        if (op.Name != PartOperator.Set && op.Name != PartOperator.ReplaceBy)
        {
            var list = new Dictionary<string, object?>(StringComparer.Ordinal) { ["type"] = "array" };
            if (entries is not null) list["items"] = entries;
            return list;
        }
        if (entries is not null) root["items"] = entries;
        return Refinement(type, part.Name) is { } refined
            ? new Dictionary<string, object?>(StringComparer.Ordinal) { ["allOf"] = new List<object?> { root, refined } }
            : root;
    }

    private static IReadOnlyDictionary<string, object?> Entry(IReadOnlyDictionary<string, object?> items, PartMint? mint, PartOperator op)
    {
        var required = items.GetValueOrDefault("required") is System.Collections.IEnumerable r ? r.Cast<object?>().OfType<string>().ToList() : [];
        if (op.Name == PartOperator.Upsert)
        {
            if (op.UpsertBy is null || required.Contains(op.UpsertBy)) return items;
            return new Dictionary<string, object?>(items, StringComparer.Ordinal) { ["required"] = required.Append(op.UpsertBy).Cast<object?>().ToList() };
        }
        if (mint is null) return items;
        var entry = new Dictionary<string, object?>(items, StringComparer.Ordinal) { ["required"] = required.Where(n => n != mint.Key).Cast<object?>().ToList() };
        if (mint.Shorthand is null) return entry;
        var shorthand = (items.GetValueOrDefault("properties") as IReadOnlyDictionary<string, object?>)?.GetValueOrDefault(mint.Shorthand) ?? new Dictionary<string, object?> { ["type"] = "string" };
        return new Dictionary<string, object?>(StringComparer.Ordinal) { ["anyOf"] = new List<object?> { entry, shorthand } };
    }
}
