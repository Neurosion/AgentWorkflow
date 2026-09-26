using System.ComponentModel;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Enforcement.Flags;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentWorkflow.Mcp.Tools.Enforcement.Flags;

[McpServerToolType]
public sealed class FlagTools(RaiseFlag raiseFlag)
{
    [McpServerTool(Name = ToolNames.RaiseFlag, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Create a flag child item under any item, in any state, without a lease. The item's state and lease are unchanged. Returns the flag id.")]
    public async Task<CallToolResult> RaiseFlagAsync(
        [Description("Work item id to flag.")] string item,
        [Description("Flag category, e.g. design-gap, build-failure.")] string category,
        [Description("What is wrong and what is needed.")] string text,
        CancellationToken ct) =>
        ToolResults.From(await raiseFlag.RunAsync(item, category, text, ct));
}
