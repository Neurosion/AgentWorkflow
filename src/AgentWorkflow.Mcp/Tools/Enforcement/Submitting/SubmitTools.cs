using System.ComponentModel;
using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Enforcement.Submitting;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentWorkflow.Mcp.Tools.Enforcement.Submitting;

[McpServerToolType]
public sealed class SubmitTools(Submit submit)
{
    [McpServerTool(Name = ToolNames.Submit, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Submit stage output for an item: every failing reason is returned and nothing is written, or the item moves to its next state, your lease is released, and parents advance by rollup.")]
    public async Task<CallToolResult> SubmitAsync(
        [Description("Work item id.")] string item,
        [Description("Stage output object, per the stage's output schema; {} when the state has no stage.")] JsonElement output,
        [Description("Trigger to fire; needed only when more than one could apply (see list_permitted_actions).")] string? trigger = null,
        [Description("Plan only: returns every state change the submit would cascade into and writes nothing.")] bool dryRun = false,
        CancellationToken ct = default) =>
        ToolResults.From(await submit.RunAsync(item, output, trigger, dryRun, ct));
}
