using System.Collections;

namespace AgentWorkflow.Core.Contracts;

// Facet: repo-relative globs an item may touch. Empty means nothing is allowed (fail-closed, as in the product).
public sealed record FileScope(IReadOnlyList<string> Globs) : IItemFacet<FileScope>
{
    public static string Key => "scope";

    public static FileScope Empty { get; } = new([]);

    // Not blank, not rooted, no '..' segment.
    public static Outcome<FileScope> Create(IEnumerable<string> globs)
    {
        var list = globs.ToList();
        foreach (var g in list)
        {
            var reason = string.IsNullOrWhiteSpace(g) ? "is blank"
                : g[0] is '/' or '\\' || (g.Length > 1 && char.IsAsciiLetter(g[0]) && g[1] == ':') ? "is not repo-relative"
                : g.Split('/', '\\').Contains("..") ? "contains '..'"
                : null;
            if (reason is not null) return Outcome<FileScope>.Fail("invalid-scope", $"Glob '{g}' {reason}.");
        }
        return new Outcome<FileScope>.Ok(new FileScope(list));
    }

    public static object? Encode(FileScope value) => value.Globs.Cast<object?>().ToList();

    public static Outcome<FileScope> Decode(object? tree)
    {
        var list = StringList.Decode(tree, Key);
        return list.IsOk ? Create(list.Value!) : Outcome<FileScope>.Fail(list.Violation!);
    }
}

internal static class StringList
{
    public static Outcome<IReadOnlyList<string>> Decode(object? tree, string key)
    {
        if (tree is null) return new Outcome<IReadOnlyList<string>>.Ok([]);
        if (tree is string || tree is not IEnumerable items)
            return Outcome<IReadOnlyList<string>>.Fail("invalid-facet", $"'{key}' must be a list.");
        var result = new List<string>();
        foreach (var item in items)
        {
            if (item is not string s) return Outcome<IReadOnlyList<string>>.Fail("invalid-facet", $"'{key}' entries must be strings.");
            result.Add(s);
        }
        return new Outcome<IReadOnlyList<string>>.Ok(result);
    }
}
