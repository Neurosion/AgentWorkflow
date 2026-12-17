using AgentWorkflow.Application.Views;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Flows;

// What the workflow_summary, check_relations and get_workflow tools and the dashboard's inbox call. The views are the wire shapes;
// the implementation behind them is the composition root's choice.
public interface IWorkflowSummaryFlow
{
    Task<Outcome<WorkflowSummaryView>> RunAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct);
}

public interface ICheckRelationsFlow
{
    Task<Outcome<RelationCheckView>> RunAsync(CancellationToken ct);
}

public interface IHumanInboxFlow
{
    Task<Outcome<HumanInboxView>> RunAsync(CancellationToken ct);
}

public interface IWorkflowFlow
{
    Task<Outcome<object>> RunAsync(string? type, string? view, CancellationToken ct);
}
