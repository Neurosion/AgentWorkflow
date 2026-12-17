using System.Collections;

namespace AgentWorkflow.Core.Contracts;

// Facet: typed links to other items (product Relation: kind -> target). Encoded as a map kind -> list of ids.
// Distinct targets per kind, order kept. Parent and blocked-by stay plain HierarchyFields (the store index reads them).
public sealed record Relations(IReadOnlyDictionary<string, IReadOnlyList<string>> ByKind) : IItemFacet<Relations>
{
    public static string Key => "links";

    public static Relations Empty { get; } = new(new Dictionary<string, IReadOnlyList<string>>());

    public IReadOnlyList<string> Targets(string kind) => ByKind.GetValueOrDefault(kind) ?? [];

    public Relations Add(string kind, string target)
    {
        if (Targets(kind).Contains(target)) return this;
        var next = ByKind.ToDictionary(p => p.Key, p => p.Value);
        next[kind] = [.. Targets(kind), target];
        return new(next);
    }

    public static object? Encode(Relations value) =>
        value.ByKind.ToDictionary(p => p.Key, p => (object?)p.Value.Cast<object?>().ToList());

    public static Outcome<Relations> Decode(object? tree)
    {
        if (tree is null) return new Outcome<Relations>.Ok(Empty);
        if (tree is not IReadOnlyDictionary<string, object?> map)
            return Outcome<Relations>.Fail("invalid-facet", $"'{Key}' must be a mapping.");
        var result = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var (kind, raw) in map)
        {
            var ids = StringList.Decode(raw is IEnumerable ? raw : null, $"{Key}.{kind}");
            if (raw is not IEnumerable || raw is string) return Outcome<Relations>.Fail("invalid-facet", $"'{Key}.{kind}' must be a list.");
            if (!ids.IsOk) return Outcome<Relations>.Fail(ids.Violation!);
            result[kind] = ids.Value!;
        }
        return new Outcome<Relations>.Ok(new Relations(result));
    }
}
