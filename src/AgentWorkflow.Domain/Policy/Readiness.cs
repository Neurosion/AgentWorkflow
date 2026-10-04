using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

// Claimable iff this returns nothing. Every unmet reason is returned so no-ready-task can list them all.
internal static class Readiness
{
    public static IReadOnlyList<Violation> Check(
        WorkflowDefinition def,
        TransitionDefinition claim,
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
            .. type is null ? [] : Stage(type, claim, item),
            .. Assignee(claim, item),
            .. Lease(item, actor, now),
            .. new[] { item }.Concat(ctx.Ancestors).DistinctBy(i => i.Id).SelectMany(from => Dependencies(def, from, byId)),
            .. reconcile.Blocking,
        ];
    }

    // Judged by the item's own type: a same-named state of another type never makes this item claimable.
    private static IEnumerable<Violation> Stage(ItemTypeDefinition type, TransitionDefinition claim, WorkItem item) =>
        type.ClaimAt(claim.From) is not { } own || !own.Roles.SequenceEqual(claim.Roles)
            ? [NotReady($"Stage '{claim.From}' is not a stage of type '{type.Name}'.", item.Id.Value)]
            : item.State != claim.From
                ? [NotReady($"Item is in '{item.State}', not stage state '{claim.From}'.", item.Id.Value)]
                : [];

    // Assignment directs, the lease still gives exclusivity: only another role's assignment blocks.
    private static IEnumerable<Violation> Assignee(TransitionDefinition claim, WorkItem item) =>
        item.Assignee is { } assignee && !claim.Roles.Contains(assignee)
            ? [NotReady($"Item is assigned to '{assignee}', not '{string.Join(", ", claim.Roles)}'. Unassign it (blank assignee) or have '{assignee}' claim it.", assignee.Value)]
            : [];

    private static IEnumerable<Violation> Lease(WorkItem item, Actor actor, DateTimeOffset now) =>
        LeaseRules.IsForeignLive(item.Lease, actor.Id, now)
            ? [new(ViolationCode.LeaseHeld, $"Item '{item.Id}' is leased by '{item.Lease!.Owner}' until {item.Lease.Expires:O}.", item.Lease.Owner.Value)]
            : [];

    // F-34: a sibling edge (same non-null parent) is judged by satisfies-siblings only, any other edge by satisfies-dependencies only.
    private static IEnumerable<Violation> Dependencies(WorkflowDefinition def, WorkItem from, IReadOnlyDictionary<WorkItemId, WorkItem> deps)
    {
        var blocking = def.Links.Where(l => l.Blocking).Select(l => l.Name).ToHashSet();
        foreach (var id in from.Relations.Where(r => blocking.Contains(r.Kind.Value)).Select(r => r.Target).Distinct())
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
