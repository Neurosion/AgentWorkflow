namespace AgentWorkflow.Domain.Primitives;

// Globs relative to the repo root. Empty is valid; policy treats it as fail-closed.
public sealed record FileScope
{
    public static FileScope Empty { get; } = new([]);

    public FileScope(IEnumerable<string> globs)
    {
        var list = globs.ToList();
        var violations = Validate(list);
        if (violations.Count > 0)
        {
            throw new ArgumentException(string.Join(" ", violations.Select(v => v.Message)), nameof(globs));
        }

        Globs = list.AsReadOnly();
    }

    public IReadOnlyList<string> Globs { get; }

    public bool IsEmpty => Globs.Count == 0;

    public static Outcome<FileScope> Create(IEnumerable<string> globs)
    {
        var list = globs.ToList();
        var violations = Validate(list);
        return violations.Count == 0 ? Outcome.Ok(new FileScope(list)) : Outcome.Fail<FileScope>(violations);
    }

    public bool Equals(FileScope? other) => other is not null && Globs.SequenceEqual(other.Globs);

    public override int GetHashCode() =>
        Globs.Aggregate(new HashCode(), (h, g) => { h.Add(g); return h; }).ToHashCode();

    private static List<Violation> Validate(IEnumerable<string?> globs) =>
        globs.Select(Check).OfType<Violation>().ToList();

    private static Violation? Check(string? glob) =>
        string.IsNullOrWhiteSpace(glob) ? Reject(glob, "is blank")
        : IsRooted(glob) ? Reject(glob, "is not repo-relative")
        : glob.Split('/', '\\').Contains("..") ? Reject(glob, "contains '..'")
        : null;

    private static bool IsRooted(string glob) =>
        glob[0] is '/' or '\\' || (glob.Length > 1 && char.IsAsciiLetter(glob[0]) && glob[1] == ':');

    private static Violation Reject(string? glob, string reason) =>
        new(ViolationCode.Rejected, $"Glob '{glob}' {reason}.", glob);
}
