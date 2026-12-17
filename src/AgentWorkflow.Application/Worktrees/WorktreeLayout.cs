namespace AgentWorkflow.Application.Worktrees;

// Where a claimed item's work happens. `{id}` in either pattern is replaced by the item id.
public sealed record WorktreeLayout(string RepoRoot, string BranchPattern, string PathPattern)
{
    public const string IdToken = "{id}";

    public string Branch(string id) => BranchPattern.Replace(IdToken, id, StringComparison.Ordinal);

    public string Path(string id) => PathPattern.Replace(IdToken, id, StringComparison.Ordinal);

    public bool Configured => System.IO.Path.IsPathRooted(RepoRoot);

    public string Absolute(string id) => System.IO.Path.GetFullPath(System.IO.Path.Combine(RepoRoot, Path(id)));
}
