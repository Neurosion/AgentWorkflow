using System.ComponentModel;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Enforcement.Claiming;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentWorkflow.Mcp.Tools.Enforcement.Claiming;

[McpServerToolType]
public sealed class ClaimTools(ClaimNext claimNext, ListReadyWork listReadyWork)
{
    [McpServerTool(Name = ToolNames.ClaimNext, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Lease the next ready item in a stage your role owns, or renew the one you already hold. Returns {item, type, parent, fileScope?, leaseExpires}; none ready → no-ready-task listing every candidate's reasons.")]
    public async Task<CallToolResult> ClaimNextAsync(
        [Description("This session's role.")] string role, CancellationToken ct) =>
        ToolResults.From(await claimNext.RunAsync(role, ct));

    [McpServerTool(Name = ToolNames.ListReadyWork, ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Every item ready to claim in a stage your role owns, without leasing any of it. Same order claim_next would try them in. Returns {items: [{item, type, parent, held}]}.")]
    public async Task<CallToolResult> ListReadyWorkAsync(
        [Description("This session's role.")] string role, CancellationToken ct) =>
        ToolResults.From(await listReadyWork.RunAsync(role, ct));
}
