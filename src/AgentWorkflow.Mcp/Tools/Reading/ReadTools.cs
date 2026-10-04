using System.ComponentModel;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Reading;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentWorkflow.Mcp.Tools.Reading;

[McpServerToolType]
public sealed class ReadTools(
    GetWorkItem getWorkItem,
    QueryWorkItems queryWorkItems,
    GetContext getContext,
    GetDerivedState getDerivedState,
    ListPermittedActions listPermittedActions,
    GetRoleTools getRoleTools,
    GetRoles getRoles)
{
    [McpServerTool(Name = ToolNames.GetWorkItem, ReadOnly = true, Idempotent = true)]
    [Description("One work item: type, state, parent, children {id, type, state}, lease, relations, and its reconcile report (blocking, warnings). No sections; use get_context.")]
    public async Task<CallToolResult> GetWorkItemAsync(
        [Description("Work item id.")] string item, CancellationToken ct) =>
        ToolResults.From(await getWorkItem.RunAsync(item, ct));

    [McpServerTool(Name = ToolNames.QueryWorkItems, ReadOnly = true, Idempotent = true)]
    [Description("Work items matching every given predicate. A predicate the store can't answer fails with not-supported naming it; it never returns a partial list.")]
    public async Task<CallToolResult> QueryWorkItemsAsync(
        [Description("Field equality, e.g. {\"type\": \"task\", \"parent\": \"AW-US-1\", \"status\": \"backlog\"}.")] Dictionary<string, string>? fields = null,
        [Description("Tags the item must carry.")] string[]? tags = null,
        [Description("Relation kind → target id, e.g. {\"depends-on\": \"AW-US-1-T1\"}.")] Dictionary<string, string>? relations = null,
        [Description("Section name → regex over that section's text.")] Dictionary<string, string>? sections = null,
        CancellationToken ct = default) =>
        ToolResults.From(await queryWorkItems.RunAsync(new WorkItemFilter(fields, tags, relations, sections), ct));

    [McpServerTool(Name = ToolNames.GetContext, ReadOnly = true, Idempotent = true)]
    [Description("The sections a stage may read: the stage's projection of the item, plus an index (name, chars) of the parent sections the stage declares. Fetch one parent section's text with section + parent=true.")]
    public async Task<CallToolResult> GetContextAsync(
        [Description("Work item id.")] string item,
        [Description("Stage, named by its state.")] string stage,
        [Description("Name of one declared parent section to fetch in full (exact match); needs parent=true.")] string? section = null,
        [Description("True with section: read from the parent item.")] bool parent = false,
        CancellationToken ct = default) =>
        ToolResults.From(await getContext.RunAsync(item, stage, section, parent, ct));

    [McpServerTool(Name = ToolNames.GetDerivedState, ReadOnly = true, Idempotent = true)]
    [Description("Derived states that hold for the item now (rule names from the workflow definition).")]
    public async Task<CallToolResult> GetDerivedStateAsync(
        [Description("Work item id.")] string item, CancellationToken ct) =>
        ToolResults.From(await getDerivedState.RunAsync(item, ct));

    [McpServerTool(Name = ToolNames.ListPermittedActions, ReadOnly = true, Idempotent = true)]
    [Description("Triggers this session's role could fire on the item now; output-dependent conditions and guards are checked on submit.")]
    public async Task<CallToolResult> ListPermittedActionsAsync(
        [Description("Work item id.")] string item, CancellationToken ct) =>
        ToolResults.From(await listPermittedActions.RunAsync(item, ct));

    [McpServerTool(Name = ToolNames.GetRoleTools, ReadOnly = true, Idempotent = true)]
    [Description("Tool names a role may call. Omit role to list every role. Generate persona tool allowlists from this so they match server-side enforcement.")]
    public async Task<CallToolResult> GetRoleToolsAsync(
        [Description("Role to look up; omit for every role.")] string? role = null,
        CancellationToken ct = default) =>
        ToolResults.From(await getRoleTools.RunAsync(role, ct));

    [McpServerTool(Name = ToolNames.GetRoles, ReadOnly = true, Idempotent = true)]
    [Description("Available roles")]
    public async Task<CallToolResult> GetRolesAsync(CancellationToken ct = default) =>
        ToolResults.From(await getRoles.RunAsync(ct));
}
