using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Application.Worktrees;

public sealed record WorktreeState(string Path, bool Created);

// Adapter over the source-control tool. Idempotent: an existing worktree for the path is returned, not recreated.
public interface IWorktreeGateway
{
    Task<Outcome<WorktreeState>> EnsureAsync(string repoRoot, string branch, string relativePath, CancellationToken ct);
}
