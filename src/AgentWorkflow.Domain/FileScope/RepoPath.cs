using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Scoping;

// Lexical only: symlinks are the client's job (it realpaths before relativizing).
public static class RepoPath
{
    public static Outcome<string> Normalize(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\0', StringComparison.Ordinal))
        {
            return Reject(path, "is empty or contains NUL");
        }

        var slashed = path.Replace('\\', '/');
        if (slashed[0] == '/' || (slashed.Length > 1 && slashed[1] == ':'))
        {
            return Outside(path, "is rooted");
        }

        if (slashed[^1] == '/')
        {
            return Reject(path, "names a directory");
        }

        var parts = new List<string>();
        foreach (var part in slashed.Split('/'))
        {
            if (part is "" or ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (parts.Count == 0)
                {
                    return Outside(path, "escapes the repo root");
                }

                parts.RemoveAt(parts.Count - 1);
                continue;
            }

            parts.Add(part);
        }

        return parts.Count == 0 ? Reject(path, "names the repo root") : Outcome.Ok(string.Join('/', parts));
    }

    private static Outcome<string> Outside(string path, string reason) =>
        Outcome.Fail<string>(new Violation(ViolationCode.PathOutsideRoot, $"Path '{path}' {reason}.", path));

    private static Outcome<string> Reject(string? path, string reason) =>
        Outcome.Fail<string>(new Violation(ViolationCode.PathOutsideRoot, $"Path '{Printable(path)}' {reason}; it names no file under the repo root.", path));

    private static string? Printable(string? path) => path?.Replace("\0", "\\0", StringComparison.Ordinal);
}
