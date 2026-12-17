using AgentWorkflow.Application.Views;
using AgentWorkflow.Core.Contracts;
using ItemView = AgentWorkflow.Application.Views.ItemView;

namespace AgentWorkflow.Application.Flows;

// What the get_item, get_context and query_work_items tools call. The views are the wire shapes agents see; the implementation
// behind them is the composition root's choice.
public interface IGetItemFlow
{
    Task<Outcome<ItemView>> RunAsync(string? item, bool includeTerminal, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct);
}

public interface IGetContextFlow
{
    Task<Outcome<ContextView>> RunAsync(string? item, string? stage, string? part, bool parent, CancellationToken ct);
}

public interface IQueryFlow
{
    Task<Outcome<QueryResult>> RunAsync(WorkItemSearch query, CancellationToken ct);
}
