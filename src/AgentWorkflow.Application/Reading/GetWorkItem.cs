using AgentWorkflow.Application.Context;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Application.Reading;

// Reconcile annotates the read; it is never trusted silently and never repaired here.
public sealed class GetWorkItem(ItemContextLoader loader, IWorkflowRuntime workflow)
{
    public Task<Outcome<WorkItemView>> RunAsync(string? id, CancellationToken ct) =>
        loader.ProjectAsync(id, loaded =>
        {
            var ctx = loaded.Context;
            var item = ctx.Item;
            var reconcile = workflow.Policy.Reconcile(workflow.Definition, ctx);
            return new WorkItemView(
                item.Id.Value,
                item.Type.Value,
                item.Title,
                item.State.Value,
                item.Parent?.Value,
                [.. ctx.Children.Select(c => new ChildView(c.Id.Value, c.Type.Value, c.State.Value))],
                item.Lease is { } lease ? new LeaseView(lease.Owner.Value, lease.Expires) : null,
                item.Priority,
                item.Tags,
                [.. item.Relations.Where(r => !r.Kind.IsHierarchy).Select(r => new RelationView(r.Kind.Value, r.Target.Value))],
                new ReconcileView(ViolationView.Of(reconcile.Blocking), ViolationView.Of(reconcile.Warnings)),
                DecisionView.PendingOf(item));
        }, ct);
}
