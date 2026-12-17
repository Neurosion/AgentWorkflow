using System.ComponentModel;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Application.Flows;

namespace AgentWorkflow.Application.Tools.Reporting;

[ToolSet(ToolProfile.Operator)]
// The operator launch profile's whole surface; agents never register these.
public sealed class OperatorTools(IWorkflowSummaryFlow workflowSummary, ICheckRelationsFlow checkRelations, IRoleToolsFlow getRoleTools)
{
    [Tool(Name = ToolNames.WorkflowSummary, ReadOnly = true, Idempotent = true)]
    [Description("Whole-store summary: per type/state counts, live and expired leases, transitions across items. from/to filter transitions. A capped scan says truncated: true.")]
    public async Task<ToolReply> WorkflowSummaryAsync(
        [Description("Inclusive start.")] DateTimeOffset? from = null,
        [Description("Inclusive end.")] DateTimeOffset? to = null,
        CancellationToken ct = default) =>
        ToolReply.From(await workflowSummary.RunAsync(from, to, ct));

    [Tool(Name = ToolNames.CheckRelations, ReadOnly = true, Idempotent = true)]
    [Description("Lint of stored links: dangling-relation (target matches no item), unknown-parent (parent matches no item), obsolete items included. A capped scan says truncated: true.")]
    public async Task<ToolReply> CheckRelationsAsync(CancellationToken ct = default) =>
        ToolReply.Listing(await checkRelations.RunAsync(ct), "findings");

    [Tool(Name = ToolNames.GetRoleTools, ReadOnly = true, Idempotent = true)]
    [Description("Tool names a role may call. Omit role to list every role. Generate role tool allowlists from this so they match server-side enforcement.")]
    public async Task<ToolReply> GetRoleToolsAsync(
        [Description("Role to look up; omit for every role.")] string? role = null,
        CancellationToken ct = default) =>
        ToolReply.Listing(await getRoleTools.RunAsync(role, ct), "roles");
}
