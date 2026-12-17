namespace AgentWorkflow.Application;

public static class ToolNames
{
    public const string GetItem = "get_item";
    public const string QueryWorkItems = "query_work_items";
    public const string GetContext = "get_context";
    public const string GetRoleTools = "get_role_tools";
    public const string ClaimNext = "claim_next";
    public const string Submit = "submit";
    public const string CheckFileScope = "check_file_scope";
    public const string Assign = "assign";
    public const string WorkflowSummary = "workflow_summary";
    public const string GetWorkflow = "get_workflow";
    public const string CheckRelations = "check_relations";
    public const string CreateItem = "create_item";
    public const string ListPendingPlans = "list_pending_plans";
    public const string ResolvePlan = "resolve_plan";
    public const string ResumePlans = "resume_plans";

    // Every role gets these: answering a decision or working a task needs the item.
    public static IReadOnlyList<string> ItemTools { get; } = [GetItem, QueryWorkItems, GetContext];

    // Definition readers, plus any role a create names (it needs the creates view), get this; not every role.
    public static IReadOnlyList<string> DefinitionTools { get; } = [GetWorkflow];

    // Only roles some create names get these: others never see a tool they could not use.
    public static IReadOnlyList<string> CreateItemTools { get; } = [CreateItem];

    // Registered by the agent launch profile (Server:Profile=agent).
    public static IReadOnlyList<string> Agent { get; } =
        [ClaimNext, GetItem, GetContext, Submit, QueryWorkItems, CheckFileScope, CreateItem, Assign, GetWorkflow];

    // Registered by the operator launch profile; granted to operator roles only.
    public static IReadOnlyList<string> Operator { get; } = [WorkflowSummary, CheckRelations, GetRoleTools, ListPendingPlans, ResolvePlan, ResumePlans];
}
