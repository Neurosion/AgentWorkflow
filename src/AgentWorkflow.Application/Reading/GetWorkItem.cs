using AgentWorkflow.Application.Context;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Application.Reading;

// Reconcile annotates the read; it is never trusted silently and never repaired here.
// A relation is stored once, on its source; the target sees it under the catalog's inverse name, found by query.
public sealed class GetWorkItem(ItemContextLoader loader, IWorkflowRuntime workflow, IWorkItemReader reader)
{
    // Notes written before the catalog stored both directions of one relationship: a stored depends-on and a stored blocks.
    private static readonly IReadOnlyDictionary<RelationKind, RelationKind> LegacyOpposite = new Dictionary<RelationKind, RelationKind>
    {
        [RelationKind.DependsOn] = RelationKind.Blocks,
        [RelationKind.Blocks] = RelationKind.DependsOn,
    };

    public async Task<Outcome<WorkItemView>> RunAsync(string? id, CancellationToken ct)
    {
        var read = await Stored(id, ct);
        if (read is not Outcome<WorkItemView>.Ok { Value: var view })
        {
            return read;
        }

        var stored = view.Relations.Select(r => new Relation(new RelationKind(r.Kind), new WorkItemId(r.Target))).ToHashSet();
        var inverse = await InverseAsync(new WorkItemId(view.Id), stored, ct);
        return Outcome.Ok(view with { Relations = [.. view.Relations, .. inverse] });
    }

    private async Task<IReadOnlyList<RelationView>> InverseAsync(WorkItemId id, IReadOnlySet<Relation> stored, CancellationToken ct)
    {
        var derived = new List<RelationView>();
        foreach (var link in workflow.Definition.Links)
        {
            var kind = new RelationKind(link.Name);
            var query = new RelationTo(kind, id);
            if (reader.Capabilities.Check(query).Count > 0)
            {
                continue;
            }

            await foreach (var source in reader.QueryAsync(query, ct))
            {
                var from = source.Value.Id;
                if (!IsStoredAsLegacyOpposite(stored, kind, from) && !derived.Contains(new(link.Inverse, from.Value)))
                {
                    derived.Add(new(link.Inverse, from.Value));
                }
            }
        }

        return derived;
    }

    // The item already stores the same relationship from its own side, under the other legacy name.
    private static bool IsStoredAsLegacyOpposite(IReadOnlySet<Relation> stored, RelationKind kind, WorkItemId from) =>
        LegacyOpposite.TryGetValue(kind, out var opposite) && stored.Contains(new Relation(opposite, from));

    private Task<Outcome<WorkItemView>> Stored(string? id, CancellationToken ct) =>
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
                new ReconcileView(ViolationView.Of(reconcile.Blocking), ViolationView.Of(reconcile.Warnings)));
        }, ct);
}
