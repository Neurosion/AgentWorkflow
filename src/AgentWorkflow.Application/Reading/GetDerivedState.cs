using AgentWorkflow.Application.Context;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Application.Reading;

public sealed class GetDerivedState(ItemContextLoader loader, IWorkflowRuntime workflow)
{
    public Task<Outcome<DerivedStateView>> RunAsync(string? id, CancellationToken ct) =>
        loader.ProjectAsync(id, loaded => new DerivedStateView(
            loaded.Context.Item.Id.Value,
            loaded.Context.Item.State.Value,
            [.. workflow.Policy.Derive(workflow.Definition, loaded.Context).Select(s => s.Value)]), ct);
}
