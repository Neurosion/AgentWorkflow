using System.ComponentModel;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Reporting;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentWorkflow.Mcp.Tools.Reporting;

[McpServerToolType]
public sealed class ReportTools(GetWorkflowState workflowState, GetWorkflow getWorkflow, CheckRelations checkRelations)
{
    [McpServerTool(Name = ToolNames.WorkflowState, ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("One item's type, state, stage role, lease (holder, expiry, live), assignee, priority, this role's next moves, each with blockers (state checks, no output needed) and requires (output schema, required fields, when, allowed output keys), claim blockers, children, transition history. from/to filter the transition history.")]
    public async Task<CallToolResult> WorkflowStateAsync(
        [Description("Work item id.")] string item_id,
        [Description("Inclusive start.")] DateTimeOffset? from = null,
        [Description("Inclusive end.")] DateTimeOffset? to = null,
        CancellationToken ct = default) =>
        ToolResults.From(await workflowState.ItemAsync(item_id, from, to, ct));

    [McpServerTool(Name = ToolNames.WorkflowSummary, ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Whole-store summary: per type/state counts, live and expired leases, transitions across items. from/to filter transitions. A capped scan says truncated: true.")]
    public async Task<CallToolResult> WorkflowSummaryAsync(
        [Description("Inclusive start.")] DateTimeOffset? from = null,
        [Description("Inclusive end.")] DateTimeOffset? to = null,
        CancellationToken ct = default) =>
        ToolResults.From(await workflowState.SummaryAsync(from, to, ct));

    [McpServerTool(Name = ToolNames.WorkflowSendBacks, ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Review send-backs (outcome findings) counted per type/stage and per item, most first. item_id limits it to one item (count 0 when never sent back); from/to filter by when the review happened. A capped scan says truncated: true.")]
    public async Task<CallToolResult> WorkflowSendBacksAsync(
        [Description("Work item id; omit for every item.")] string? item_id = null,
        [Description("Inclusive start.")] DateTimeOffset? from = null,
        [Description("Inclusive end.")] DateTimeOffset? to = null,
        CancellationToken ct = default) =>
        ToolResults.From(await workflowState.SendBacksAsync(item_id, from, to, ct));

    [McpServerTool(Name = ToolNames.GetWorkflow, ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("The loaded workflow outline: per type states, claims (roles, context) and transitions (triggers, roles, when, output keys). full=true adds guards, effects, gates, advances, derived rules, allowed children.")]
    public CallToolResult GetWorkflow(
        [Description("Item type; omit for every type.")] string? type = null,
        [Description("True for the full definition instead of the outline.")] bool full = false) =>
        ToolResults.From(getWorkflow.RunJson(type, full));

    [McpServerTool(Name = ToolNames.GetWorkflowDiagram, ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("One Mermaid stateDiagram-v2 per type.")]
    public CallToolResult GetWorkflowDiagram(
        [Description("Item type; omit for every type.")] string? type = null) =>
        ToolResults.From(getWorkflow.RunMermaid(type));

    [McpServerTool(Name = ToolNames.CheckRelations, ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Lint of stored links: dangling-relation (target matches no item), missing-parent (parentless item whose type needs one), unknown-parent (parent matches no item), obsolete items included. Empty findings = clean. A capped scan says truncated: true.")]
    public async Task<CallToolResult> CheckRelationsAsync(CancellationToken ct = default) =>
        ToolResults.From(await checkRelations.RunAsync(ct));
}
