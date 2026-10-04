using AgentWorkflow.Application.Reading;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Application.Context;

public sealed record LoadedItem(ItemContext Context, ConcurrencyToken Token, IReadOnlyList<WorkItem> Dependencies);

// Pre-fetches what policy needs so it stays sync. Stores answer single hops only, so the parent chain is walked here.
public sealed class ItemContextLoader(IWorkItemReader reader, HierarchyOptions hierarchy)
{
    public async Task<Outcome<LoadedItem>> LoadAsync(WorkItemId id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(id);
        var childQuery = WorkItemQuery.ChildOf(id);
        if (reader.Capabilities.Check(childQuery) is { Count: > 0 } unsupported)
        {
            return Outcome.Fail<LoadedItem>(unsupported);
        }

        if (await reader.GetAsync(id, ct) is not { } read)
        {
            return Outcome.Fail<LoadedItem>(Reads.NotFound(id.Value));
        }

        var ancestors = await AncestorsAsync(read.Value, ct);
        var children = new List<WorkItem>();
        await foreach (var child in reader.QueryAsync(childQuery, ct))
        {
            children.Add(child.Value);
        }

        var deps = await DependenciesAsync(ancestors.Prepend(read.Value), ct);
        var cause = read.Value.Transitions is [.., { Cause: { } causeId }] ? (await reader.GetAsync(causeId, ct))?.Value : null;
        return Outcome.Ok(new LoadedItem(new ItemContext(read.Value, ancestors, children, read.Store, cause), read.Token, deps));
    }

    // Stops at a missing parent, after a revisit, or one past MaxDepth: the last two stay in the list for reconcile.
    private async Task<IReadOnlyList<WorkItem>> AncestorsAsync(WorkItem item, CancellationToken ct)
    {
        var ancestors = new List<WorkItem>();
        var seen = new HashSet<WorkItemId> { item.Id };
        for (var next = item.Parent; next is not null && ancestors.Count <= hierarchy.MaxDepth;)
        {
            if (await reader.GetAsync(next, ct) is not { } parent)
            {
                break;
            }

            ancestors.Add(parent.Value);
            if (!seen.Add(parent.Value.Id))
            {
                break;
            }

            next = parent.Value.Parent;
        }

        return ancestors;
    }

    // Which relations block is the workflow's catalog; the loader holds no definition, so it fetches every relation's target and readiness picks the blocking ones.
    // A missing target is left out; readiness reports it as unmet.
    private async Task<IReadOnlyList<WorkItem>> DependenciesAsync(IEnumerable<WorkItem> from, CancellationToken ct)
    {
        var deps = new List<WorkItem>();
        foreach (var id in from.SelectMany(i => i.Relations).Select(r => r.Target).Distinct())
        {
            if (await reader.GetAsync(id, ct) is { } dep)
            {
                deps.Add(dep.Value);
            }
        }

        return deps;
    }
}
