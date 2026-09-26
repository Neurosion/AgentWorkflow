namespace AgentWorkflow.Domain.Scoping;

// Receives only normalized repo-relative paths: '/'-separated, no '.', '..' or leading '/'.
public interface IGlobMatcher
{
    bool IsMatch(IReadOnlyList<string> globs, string relativePath);
}
