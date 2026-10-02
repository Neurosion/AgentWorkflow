using System.ComponentModel;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Worktrees;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentWorkflow.Mcp.Tools.Worktrees;

[McpServerToolType]
public sealed class WorktreeTools(OpenWorktree openWorktree)
{
    [McpServerTool(Name = ToolNames.OpenWorktree, Destructive = false, Idempotent = true, OpenWorld = false, ReadOnly = false)]
    [Description("Create (or return) the git branch and worktree for a file-scoped item you hold a live lease on. Returns {item, branch, path, created}. Work only inside that path.")]
    public async Task<CallToolResult> OpenWorktreeAsync(
        [Description("Work item id you hold.")] string item,
        CancellationToken ct) =>
        ToolResults.From(await openWorktree.RunAsync(item, ct));
}
