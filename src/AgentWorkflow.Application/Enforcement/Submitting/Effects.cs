using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Enforcement.Submitting;

// Targets in write order; Moved = those whose state the effects changed (they feed the rollup cascade).
internal sealed record PlannedEffects(IReadOnlyList<WorkItem> Targets, IReadOnlyList<WorkItem> Moved)
{
    public static PlannedEffects None { get; } = new([], []);
}

internal static class Effects
{
    // ctx.Item must already carry the fired transition. Only selected targets' children are read, for their gates.
    public static async Task<Outcome<PlannedEffects>> PlanAsync(
        IWorkflowRuntime workflow, TokenLedger ledger, TransitionDefinition fired, ItemContext ctx, StageOutput output,
        ActorId actor, OperationId op, DateTimeOffset now, CancellationToken ct)
    {
        if (fired.Effects.Count == 0)
        {
            return Outcome.Ok(PlannedEffects.None);
        }

        var parent = ctx.Parent;
        var siblings = parent is null
            ? []
            : (await ledger.ChildrenAsync(parent.Id, ct)).Where(c => ItemContext.IsCommitted(c, parent) && c.Id != ctx.Item.Id).ToList();
        var children = ctx.CommittedChildren.ToList();
        var relatedBy = await RelatedByAsync(ledger, fired, ctx.Item, [.. children, .. siblings, .. parent is null ? [] : new[] { parent }], ct);
        var bare = new EffectScope(ctx.Item, parent, children, siblings, output, relatedBy: relatedBy);

        var contexts = new Dictionary<WorkItemId, ItemContext>();
        foreach (var target in fired.Effects.Where(e => e.Target != EffectTarget.Self).SelectMany(bare.Resolve).DistinctBy(t => t.Id))
        {
            contexts[target.Id] = target.Id == parent?.Id
                ? new ItemContext(target, children: [ctx.Item, .. siblings])
                : new ItemContext(target, children: await ledger.ChildrenAsync(target.Id, ct));
        }

        var scope = new EffectScope(ctx.Item, parent, children, siblings, output, contexts, relatedBy);
        var before = scope.Related.ToDictionary(r => r.Id, r => r.State);
        return new EffectPlanner(workflow.Policy).Plan(workflow.Definition, fired, scope, actor, op, now) switch
        {
            Outcome<IReadOnlyList<WorkItem>>.Ok { Value: var targets } =>
                Outcome.Ok(new PlannedEffects(targets, [.. targets.Where(t => t.State != before[t.Id])])),
            Outcome<IReadOnlyList<WorkItem>>.Failed failed => Outcome.Fail<PlannedEffects>(failed.Violations),
            _ => throw new InvalidOperationException("Unknown outcome."),
        };
    }

    // Only relations an effect follows are read; a target that no longer exists is skipped.
    private static async Task<IReadOnlyDictionary<RelationKind, IReadOnlyList<WorkItem>>> RelatedByAsync(
        TokenLedger ledger, TransitionDefinition fired, WorkItem item, IReadOnlyList<WorkItem> inScope, CancellationToken ct)
    {
        var related = new Dictionary<RelationKind, IReadOnlyList<WorkItem>>();
        foreach (var relation in fired.Effects.Where(e => e.Target == EffectTarget.Related).Select(e => e.Relation).OfType<RelationKind>().Distinct())
        {
            var found = new List<WorkItem>();
            foreach (var id in item.Relations.Where(r => r.Kind == relation && r.Target != item.Id).Select(r => r.Target).Distinct())
            {
                // One instance per item: a relation target that is also a sibling must take the planner's writes once.
                if (inScope.FirstOrDefault(i => i.Id == id) is { } known)
                {
                    found.Add(known);
                }
                else if (await ledger.GetAsync(id, ct) is { } read)
                {
                    found.Add(read.Value);
                }
            }

            related[relation] = found;
        }

        return related;
    }
}
