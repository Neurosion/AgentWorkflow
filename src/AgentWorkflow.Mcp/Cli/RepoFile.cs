using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Mcp.Cli;

// Client-side half of the scope check: the server only ever sees a lexical repo-relative path, so symlinks
// and the repo root are settled here, against the real file system.
public static class RepoFile
{
    private const int MaxLinkHops = 40;

    public static Outcome<string> Relativize(string cwd, string filePath)
    {
        ArgumentNullException.ThrowIfNull(cwd);
        ArgumentNullException.ThrowIfNull(filePath);
        if (filePath.Length == 0 || filePath.Contains('\0', StringComparison.Ordinal)
            || filePath[^1] == Path.DirectorySeparatorChar || filePath[^1] == Path.AltDirectorySeparatorChar)
        {
            return Fail(filePath, "names no file");
        }

        if (!Path.IsPathRooted(cwd) || !Directory.Exists(cwd))
        {
            return Fail(cwd, "is not an existing absolute directory (cwd)");
        }

        var realCwd = RealPath(cwd);
        if (Root(realCwd) is not { } root)
        {
            return Fail(cwd, "is in no repository: no .git above it");
        }

        var target = RealPath(Path.IsPathRooted(filePath) ? filePath : Path.Combine(realCwd, filePath));
        if (Directory.Exists(target))
        {
            return Fail(filePath, "is a directory");
        }

        var relative = Path.GetRelativePath(root, target);
        return relative == "." || relative == ".." || Path.IsPathRooted(relative)
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? Fail(filePath, $"resolves to '{target}', outside the repo root '{root}'")
            : Outcome.Ok(relative.Replace(Path.DirectorySeparatorChar, '/'));
    }

    // Nearest ancestor holding .git as a directory or, in a worktree, a file.
    private static string? Root(string dir)
    {
        for (var current = dir; current is not null; current = Path.GetDirectoryName(current))
        {
            if (Path.Exists(Path.Combine(current, ".git")))
            {
                return current;
            }
        }

        return null;
    }

    // realpath(3) that tolerates a missing tail: the deepest existing ancestor is resolved (on-disk casing), the rest appended.
    // Components are walked in order so '..' after a symlink leaves the link's target, not the link's folder.
    private static string RealPath(string path)
    {
        var pending = new Stack<string>(Components(path).Reverse());
        var current = Path.GetPathRoot(path)!;
        var hops = 0;
        var missing = false;
        while (pending.TryPop(out var part))
        {
            if (part == "..")
            {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }

            var next = Path.Combine(current, part);
            if (!missing && new FileInfo(next).LinkTarget is { } link)
            {
                if (++hops > MaxLinkHops)
                {
                    throw new IOException($"Too many symbolic links resolving '{path}'.");
                }

                var linked = Path.IsPathRooted(link) ? link : Path.Combine(current, link);
                foreach (var component in Components(linked).Reverse())
                {
                    pending.Push(component);
                }

                current = Path.GetPathRoot(linked)!;
                continue;
            }

            missing = missing || !Path.Exists(next);
            current = missing ? next : Path.Combine(current, OnDiskName(current, part));
        }

        return current;
    }

    // Scope globs match case-sensitively; on a case-insensitive file system the caller's casing of an existing
    // entry would otherwise over-block. Wildcard names are left as given: they can't be searched for literally.
    private static string OnDiskName(string dir, string part)
    {
        if (part.AsSpan().IndexOfAny('*', '?') >= 0)
        {
            return part;
        }

        var options = new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = 0, IgnoreInaccessible = true };
        var names = new DirectoryInfo(dir).EnumerateFileSystemInfos(part, options).Select(e => e.Name).ToList();
        return names.Count == 1 ? names[0] : part;
    }

    private static IEnumerable<string> Components(string path) =>
        path[(Path.GetPathRoot(path)?.Length ?? 0)..]
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p != ".");

    private static Outcome<string> Fail(string path, string reason) =>
        Outcome.Fail<string>(new Violation(ViolationCode.PathOutsideRoot, $"'{path.Replace("\0", "\\0", StringComparison.Ordinal)}' {reason}.", path));
}
