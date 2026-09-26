using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

// Claimable iff this returns nothing. Every unmet reason is returned so no-ready-task can list them all.
internal static class Readiness
{
    public static IReadOnlyList<Violation> Check(
        WorkflowDefinition def,
        StageDefinition stage,
        ItemContext ctx,
        IEnumerable<WorkItem> deps,
        Actor actor,
        DateTimeOffset now,
        ReconcileReport reconcile)
    {
        var item = ctx.Item;
        var byId = deps.DistinctBy(d => d.Id).ToDictionary(d => d.Id);
        var type = def.TypeOf(item.Type) is Outcome<ItemTypeDefinition>.Ok { Value: var t } ? t : null;
        return
        [
            .. type is null ? [] : Stage(type, stage, item),
            .. Assignee(stage, item),
            .. Lease(item, actor, now),
            .. ParentState(stage, ctx),
            .. new[] { item }.Concat(ctx.Ancestors).DistinctBy(i => i.Id).SelectMany(from => Dependencies(def, from, byId)),
            .. reconcile.Blocking,
        ];
    }

    // Judged by the item's own type: a same-named state of another type never makes this item claimable.
    private static IEnumerable<Violation> Stage(ItemTypeDefinition type, StageDefinition stage, WorkItem item) =>
        type.StageAt(stage.State) is not { } own || own.Role != stage.Role
            ? [NotReady($"Stage '{stage.State}' is not a stage of type '{type.Name}'.", item.Id.Value)]
            : item.State != stage.State
                ? [NotReady($"Item is in '{item.State}', not stage state '{stage.State}'.", item.Id.Value)]
                : [];

    // Assignment directs, the lease still gives exclusivity: only another role's assignment blocks.
    private static IEnumerable<Violation> Assignee(StageDefinition stage, WorkItem item) =>
        item.Assignee is { } assignee && assignee != stage.Role
            ? [NotReady($"Item is assigned to '{assignee}', not '{stage.Role}'.", assignee.Value)]
            : [];

    private static IEnumerable<Violation> Lease(WorkItem item, Actor actor, DateTimeOffset now) =>
        LeaseRules.IsForeignLive(item.Lease, actor.Id, now)
            ? [new(ViolationCode.LeaseHeld, $"Item '{item.Id}' is leased by '{item.Lease!.Owner}' until {item.Lease.Expires:O}.", item.Lease.Owner.Value)]
            : [];

    private static IEnumerable<Violation> ParentState(StageDefinition stage, ItemContext ctx)
    {
        if (stage.ParentStates.Count == 0)
        {
            return [];
        }

        var parentId = ctx.Item.Parent?.Value ?? ctx.Item.Id.Value;
        return ctx.Parent is not { } parent
            ? [NotReady($"Stage '{stage.State}' needs a parent in [{string.Join(", ", stage.ParentStates)}]; parent '{parentId}' is missing.", parentId)]
            : stage.ParentStates.Contains(parent.State)
                ? []
                : [NotReady($"Parent '{parent.Id}' is in '{parent.State}', not in [{string.Join(", ", stage.ParentStates)}].", parent.Id.Value)];
    }

    // F-34: a sibling edge (same non-null parent) is judged by satisfies-siblings only, any other edge by satisfies-dependencies only.
    private static IEnumerable<Violation> Dependencies(WorkflowDefinition def, WorkItem from, IReadOnlyDictionary<WorkItemId, WorkItem> deps)
    {
        foreach (var id in from.Relations.Where(r => r.Kind == RelationKind.DependsOn).Select(r => r.Target).Distinct())
        {
            if (!deps.TryGetValue(id, out var dep))
            {
                yield return Unmet(id, $"Dependency '{id}' of '{from.Id}' was not found.");
                continue;
            }

            var sibling = from.Parent is not null && dep.Parent == from.Parent;
            var satisfying = sibling ? StateClass.SatisfiesSiblings : StateClass.SatisfiesDependencies;
            var met = def.TypeOf(dep.Type) is Outcome<ItemTypeDefinition>.Ok { Value: var type }
                && type.StateOf(dep.State) is { } state
                && satisfying.Includes(state);
            if (!met)
            {
                yield return Unmet(id, $"Dependency '{id}' of '{from.Id}' is '{dep.State}', not {satisfying}.");
            }
        }
    }

    private static Violation Unmet(WorkItemId dep, string message) => new(ViolationCode.DependencyUnmet, message, dep.Value);

    private static Violation NotReady(string message, string target) => new(ViolationCode.NotReady, message, target);
}
