namespace AgentWorkflow.Application;

public static class ToolNames
{
    public const string GetWorkItem = "get_work_item";
    public const string QueryWorkItems = "query_work_items";
    public const string GetContext = "get_context";
    public const string GetDerivedState = "get_derived_state";
    public const string ListPermittedActions = "list_permitted_actions";
    public const string GetRoles = "get_roles";
    public const string GetRoleTools = "get_role_tools";
    public const string ClaimNext = "claim_next";
    public const string ListReadyWork = "list_ready_work";
    public const string Submit = "submit";
    public const string RaiseFlag = "raise_flag";
    public const string AskDecision = "ask_decision";
    public const string CheckFileScope = "check_file_scope";
    public const string OpenWorktree = "open_worktree";
    public const string AnswerDecision = "answer_decision";
    public const string Assign = "assign";
    public const string WorkflowState = "workflow_state";
    public const string WorkflowSummary = "workflow_summary";
    public const string GetWorkflow = "get_workflow";
    public const string GetWorkflowDiagram = "get_workflow_diagram";

    public static IReadOnlyList<string> Read { get; } =
        [GetWorkItem, QueryWorkItems, GetContext, GetDerivedState, ListPermittedActions, WorkflowState, WorkflowSummary, GetWorkflow, GetWorkflowDiagram, GetRoleTools, ListReadyWork];
}
