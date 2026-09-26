using AgentWorkflow.Application.Context;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Application.Reading;

// For the session actor: what it could fire now, before output-dependent `when` and guards.
public sealed class ListPermittedActions(ItemContextLoader loader, IWorkflowRuntime workflow, IActorContext session, TimeProvider time)
{
    public Task<Outcome<PermittedActionsView>> RunAsync(string? id, CancellationToken ct) =>
        loader.ProjectAsync(id, loaded => new PermittedActionsView(
            loaded.Context.Item.Id.Value,
            loaded.Context.Item.State.Value,
            session.Actor.Role.Value,
            [.. workflow.Policy.PermittedTriggers(workflow.Definition, loaded.Context, session.Actor, time.GetUtcNow()).Select(t => t.Value)]), ct);
}
