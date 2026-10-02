using AgentWorkflow.Application.Context;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Application.Reading;

public sealed class GetDerivedState(ItemContextLoader loader, IWorkflowRuntime workflow, TimeProvider time)
{
    public Task<Outcome<DerivedStateView>> RunAsync(string? id, CancellationToken ct) =>
        loader.ProjectAsync(id, loaded =>
        {
            var derived = workflow.Policy.Derive(workflow.Definition, loaded.Context, time.GetUtcNow()).Select(s => s.Value).ToList();
            return new DerivedStateView(loaded.Context.Item.Id.Value, loaded.Context.Item.State.Value, derived.FirstOrDefault(), derived);
        }, ct);
}
