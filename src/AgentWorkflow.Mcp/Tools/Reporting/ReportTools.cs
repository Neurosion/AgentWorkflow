using System.ComponentModel;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Reporting;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentWorkflow.Mcp.Tools.Reporting;

[McpServerToolType]
public sealed class ReportTools(GetWorkflowState workflowState, GetWorkflow getWorkflow)
{
    [McpServerTool(Name = ToolNames.WorkflowState, ReadOnly = true, Idempotent = true)]
    [Description("With item_id: type, state, stage role, lease (holder, expiry, live), assignee, priority, this role's next moves, each with blockers (state checks, no output needed) and requires (output schema, required fields, when, allowed output keys), claim blockers, children, transition history. Without: per type/state counts, live and expired leases, transitions across items. from/to filter transitions. A capped scan says truncated: true.")]
    public async Task<CallToolResult> WorkflowStateAsync(
        [Description("Work item id; omit for the whole store.")] string? item_id = null,
        [Description("Inclusive start, ISO 8601 date or time.")] string? from = null,
        [Description("Inclusive end, ISO 8601 date or time; a date covers the whole day.")] string? to = null,
        CancellationToken ct = default) =>
        ToolResults.From(await workflowState.RunAsync(item_id, from, to, ct));

    [McpServerTool(Name = ToolNames.GetWorkflow, ReadOnly = true, Idempotent = true)]
    [Description("The loaded workflow definition: per type states, transitions, stages, gates, advances, derived rules, allowed children (json), or one Mermaid stateDiagram-v2 per type (mermaid).")]
    public CallToolResult GetWorkflow(
        [Description("Item type; omit for every type.")] string? type = null,
        [Description("json (default) or mermaid.")] string? format = null) =>
        ToolResults.From(getWorkflow.Run(type, format));
}
