using System.ComponentModel;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Enforcement.Assignment;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentWorkflow.Mcp.Tools.Enforcement.Assignment;

[McpServerToolType]
public sealed class AssignTools(Assign assign)
{
    [McpServerTool(Name = ToolNames.Assign, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Assign an item to a role owning one of its type's stages, so that role's claim_next picks it first and other roles skip it. Omit or blank the assignee to unassign. State and lease are unchanged. The assignment is cleared at the next transition unless that transition declares keep-assignee.")]
    public async Task<CallToolResult> AssignAsync(
        [Description("Work item id.")] string item,
        [Description("Role to assign; omit or blank to unassign.")] string? assignee = null,
        CancellationToken ct = default) =>
        ToolResults.From(await assign.RunAsync(item, assignee, ct));
}
