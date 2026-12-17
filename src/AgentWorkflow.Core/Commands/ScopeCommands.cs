using Microsoft.Extensions.FileSystemGlobbing;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

// Every scope command reads the globs from the part its `part` input names (the type's `file-scope:` part, which the loader passes).
// scope-allows(path) Reads: true when the repo-relative path matches a glob of the item's file scope. Empty scope => false (fail-closed).
// A path that escapes the repo root, is rooted, empty or names a directory is a violation (`path-outside-root`), not false.
// Lease claim is a separate condition (`lease-claimed-by`); compose both in `if`.
public sealed class ScopeCommands : ICommandSource
{
    public IEnumerable<CommandSpec> Specs() =>
    [
        new("scope-allows", Effect.Reads, null, (c, _) => Task.FromResult(Allows(c))),
        new("scope-within", Effect.Reads, null, (c, _) => Task.FromResult(Within(c, true))),
        new("scope-outside", Effect.Reads, null, (c, _) => Task.FromResult(Within(c, false))),
        new("scope-offenders", Effect.Reads, null, (c, _) => Task.FromResult(Offenders(c))),
        new("paths-within", Effect.Reads, null, (c, _) => Task.FromResult(PathsWithin(c))),
    ];

    private static Outcome<CommandResult> Allows(CommandContext c)
    {
        if (!c.Inputs.TryGetValue("path", out var raw) || raw is not string path)
            return Outcome<CommandResult>.Fail("missing-input", "Missing input 'path'.");
        var normalized = Normalize(path);
        if (!normalized.IsOk) return Outcome<CommandResult>.Fail(normalized.Violation!);
        var scope = Globs(c.Item, c.Inputs.GetValueOrDefault("part") as string);
        if (!scope.IsOk) return Outcome<CommandResult>.Fail(scope.Violation!);
        if (scope.Value!.Globs.Count == 0) return Done(false);
        return Done(Matches(scope.Value.Globs, normalized.Value!));
    }

    // The item's file globs, read from the part (the `scope` part when none is named).
    public static Outcome<FileScope> Globs(ItemSnapshot item, string? part) =>
        FileScope.Decode(item.Fields.GetValueOrDefault(string.IsNullOrEmpty(part) ? FileScope.Key : part));

    // True when the normalized repo path matches any glob. Case-sensitive, '/'-separated.
    public static bool Matches(IEnumerable<string> globs, string normalizedPath)
    {
        var matcher = new Matcher(StringComparison.Ordinal);
        matcher.AddIncludePatterns(globs);
        return matcher.Match(normalizedPath).HasMatches;
    }

    // scope-within / scope-outside(patterns): the item's whole declared scope lies inside the globs `patterns` (a path set). Each scope glob is
    // matched as a literal path against them, so patterns name extensions as well as folders. An empty scope, or a glob that is not a
    // repo path, is never inside; scope-outside is the exact negation. `set` only names the path set(s); `patterns` is their union.
    private static Outcome<CommandResult> Within(CommandContext c, bool within)
    {
        var patterns = c.Inputs.TryGetValue("patterns", out var raw) ? OutputValues.Names(raw) : null;
        if (patterns is null || patterns.Count == 0) return Outcome<CommandResult>.Fail("missing-input", "Missing input 'patterns'.");
        var scope = Globs(c.Item, c.Inputs.GetValueOrDefault("part") as string);
        if (!scope.IsOk) return Outcome<CommandResult>.Fail(scope.Violation!);
        var matcher = new Matcher(StringComparison.Ordinal);
        matcher.AddIncludePatterns(patterns);
        var inside = scope.Value!.Globs.Count > 0
            && scope.Value.Globs.All(g => Normalize(g) is { IsOk: true } n && matcher.Match(n.Value!).HasMatches);
        return Done(inside == within);
    }

    // scope-offenders(paths): every path outside the item's FileScope, named in one pass. `paths` is a list or newline-separated text (the stdout of a
    // command such as a diff). Empty paths pass. Offenders are a violation (`out-of-scope-files`), not false: a `before` step only vetoes by failing.
    // Empty scope => every path is an offender (fail-closed, as scope-allows). A path that does not normalize is listed as it was given.
    private static Outcome<CommandResult> Offenders(CommandContext c)
    {
        if (!c.Inputs.TryGetValue("paths", out var raw)) return Outcome<CommandResult>.Fail("missing-input", "Missing input 'paths'.");
        var paths = PathList(raw);
        if (paths is null) return Outcome<CommandResult>.Fail("invalid-input", "Input 'paths' must be a list or text.");
        var scope = Globs(c.Item, c.Inputs.GetValueOrDefault("part") as string);
        if (!scope.IsOk) return Outcome<CommandResult>.Fail(scope.Violation!);
        var offenders = paths.Distinct(StringComparer.Ordinal)
            .Where(p => Normalize(p) is not { IsOk: true } n || !Matches(scope.Value!.Globs, n.Value!))
            .ToList();
        if (offenders.Count == 0) return Done(true);
        var allowed = scope.Value!.Globs.Count == 0 ? "empty" : string.Join(", ", scope.Value.Globs);
        return Outcome<CommandResult>.Fail("out-of-scope-files",
            $"{offenders.Count} file(s) outside the item's file scope ({allowed}): {string.Join(", ", offenders)}.");
    }

    // paths-within(paths, set): every path matches the named path set(s), whatever the item's file scope. `set` only names the sets; the loader
    // resolves them to `patterns` (their union). Offenders are a violation (`out-of-scope-files`) naming each one; no paths is `no-files`, so a
    // step cannot pass on an empty change set. A path that does not normalize is listed as it was given.
    private static Outcome<CommandResult> PathsWithin(CommandContext c)
    {
        var patterns = c.Inputs.TryGetValue("patterns", out var rawPatterns) ? OutputValues.Names(rawPatterns) : null;
        if (patterns is null || patterns.Count == 0) return Outcome<CommandResult>.Fail("missing-input", "Missing input 'patterns'.");
        if (!c.Inputs.TryGetValue("paths", out var raw)) return Outcome<CommandResult>.Fail("missing-input", "Missing input 'paths'.");
        var paths = PathList(raw);
        if (paths is null) return Outcome<CommandResult>.Fail("invalid-input", "Input 'paths' must be a list or text.");
        var set = c.Inputs.GetValueOrDefault("set") as string;
        var label = string.IsNullOrEmpty(set) ? string.Join(", ", patterns) : set;
        if (paths.Count == 0) return Outcome<CommandResult>.Fail("no-files", $"No changed files to check against path set '{label}'.");
        var offenders = paths.Distinct(StringComparer.Ordinal)
            .Where(p => Normalize(p) is not { IsOk: true } n || !Matches(patterns, n.Value!))
            .ToList();
        if (offenders.Count == 0) return Done(true);
        return Outcome<CommandResult>.Fail("out-of-scope-files",
            $"{offenders.Count} file(s) outside path set '{label}': {string.Join(", ", offenders)}.");
    }

    // A list or newline-separated text of paths, trimmed, blanks dropped; null when it is neither.
    private static List<string>? PathList(object? raw) => raw switch
    {
        null => [],
        string text => text.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList(),
        _ => OutputValues.List(raw)?.Select(OutputValues.Text).Select(p => p.Trim()).Where(p => p.Length > 0).ToList(),
    };

    // Lexical only: symlinks are the client's job.
    public static Outcome<string> Normalize(string path)
    {
        if (path.Length == 0 || path.Contains('\0')) return Reject(path, "is empty or contains NUL");
        var slashed = path.Replace('\\', '/');
        if (slashed[0] == '/' || (slashed.Length > 1 && slashed[1] == ':')) return Reject(path, "is rooted");
        if (slashed[^1] == '/') return Reject(path, "names a directory");
        var parts = new List<string>();
        foreach (var part in slashed.Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == "..")
            {
                if (parts.Count == 0) return Reject(path, "escapes the repo root");
                parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return parts.Count == 0 ? Reject(path, "names the repo root") : new Outcome<string>.Ok(string.Join('/', parts));
    }

    private static Outcome<string> Reject(string path, string reason) =>
        Outcome<string>.Fail("path-outside-root", $"Path '{path.Replace("\0", "\\0")}' {reason}.");

    private static Outcome<CommandResult> Done(bool b) => new Outcome<CommandResult>.Ok(new CommandResult(b));
}
