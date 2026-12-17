using AgentWorkflow.Application;

namespace AgentWorkflow.Cli.Tool;

// Short command -> tool. Pure alias data: every tool is also reachable as `call <tool>`.
public static class ToolVerbs
{
    public static readonly IReadOnlyDictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["list"] = ToolNames.QueryWorkItems,
        ["get"] = ToolNames.GetItem,
        ["context"] = ToolNames.GetContext,
        ["claim"] = ToolNames.ClaimNext,
        ["submit"] = ToolNames.Submit,
        ["assign"] = ToolNames.Assign,
        ["create"] = ToolNames.CreateItem,
        ["workflow"] = ToolNames.GetWorkflow,
        ["summary"] = ToolNames.WorkflowSummary,
        ["plans"] = ToolNames.ListPendingPlans,
        ["resolve-plan"] = ToolNames.ResolvePlan,
        ["resume-plans"] = ToolNames.ResumePlans,
    };
}
