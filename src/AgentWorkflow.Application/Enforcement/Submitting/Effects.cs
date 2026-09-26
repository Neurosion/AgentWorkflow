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
        var bare = new EffectScope(ctx.Item, parent, children, siblings, output);

        var contexts = new Dictionary<WorkItemId, ItemContext>();
        foreach (var target in fired.Effects.Where(e => e.Target != EffectTarget.Self).SelectMany(e => bare.Resolve(e.Target)).DistinctBy(t => t.Id))
        {
            contexts[target.Id] = target.Id == parent?.Id
                ? new ItemContext(target, children: [ctx.Item, .. siblings])
                : new ItemContext(target, children: await ledger.ChildrenAsync(target.Id, ct));
        }

        var scope = new EffectScope(ctx.Item, parent, children, siblings, output, contexts);
        var before = scope.Related.ToDictionary(r => r.Id, r => r.State);
        return new EffectPlanner(workflow.Policy).Plan(workflow.Definition, fired, scope, actor, op, now) switch
        {
            Outcome<IReadOnlyList<WorkItem>>.Ok { Value: var targets } =>
                Outcome.Ok(new PlannedEffects(targets, [.. targets.Where(t => t.State != before[t.Id])])),
            Outcome<IReadOnlyList<WorkItem>>.Failed failed => Outcome.Fail<PlannedEffects>(failed.Violations),
            _ => throw new InvalidOperationException("Unknown outcome."),
        };
    }
}
