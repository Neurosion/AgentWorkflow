using System.ComponentModel;
using AgentWorkflow.Application.Flows;

namespace AgentWorkflow.Application.Tools.Reporting;

[ToolSet(ToolProfile.Agent)]
public sealed class WorkflowTools(IWorkflowFlow getWorkflow)
{
    [Tool(Name = ToolNames.GetWorkflow, ReadOnly = true, Idempotent = true)]
    [Description("The loaded workflow. view=outline (default): per type states, claims (roles, context) and transitions (triggers, roles, when, output keys); no type = a type index. view=full: adds guards, effects, gates, advances, derived rules, allowed children. view=diagram: one Mermaid stateDiagram-v2 per type. view=creates: the item types your role may create (type, input schema, section each field fills). The definition views are for definition readers only.")]
    public async Task<ToolReply> GetWorkflowAsync(
        [Description("Item type for outline, full and diagram; omit for every type.")] string? type = null,
        [Description("outline (default), full, diagram or creates.")] string? view = null,
        CancellationToken ct = default) =>
        ToolReply.From(await getWorkflow.RunAsync(type, view, ct));
}
