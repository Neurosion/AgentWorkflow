using System.ComponentModel;
using AgentWorkflow.Application.Flows;

namespace AgentWorkflow.Application.Tools.Enforcement.Assignment;

[ToolSet(ToolProfile.Agent)]
public sealed class AssignTools(IAssignFlow assign)
{
    [Tool(Name = ToolNames.Assign, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Assign an item to a role owning one of its type's stages, so that role's claim_next picks it first and other roles skip it. Omit or blank the assignee to unassign. State and lease are unchanged. A move leaves the assignment alone; a workflow action clears it with unassign.")]
    public async Task<ToolReply> AssignAsync(
        [Description("Work item id.")] string item,
        [Description("Role to assign; omit or blank to unassign.")] string? assignee = null,
        CancellationToken ct = default) =>
        ToolReply.From(await assign.RunAsync(item, assignee, ct));
}
