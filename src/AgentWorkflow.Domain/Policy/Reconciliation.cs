using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

// Flags persisted state no legal write sequence could produce; never repairs.
internal static class Reconciliation
{
    public static ReconcileReport Of(WorkflowDefinition def, ItemContext ctx, HierarchyOptions hierarchy)
    {
        var item = ctx.Item;
        IReadOnlyList<Violation> warnings = [.. MalformedLease(item), .. ctx.Store.Warnings];
        var typeOf = def.TypeOf(item.Type);
        if (typeOf is not Outcome<ItemTypeDefinition>.Ok { Value: var type })
        {
            return new([.. ((Outcome<ItemTypeDefinition>.Failed)typeOf).Violations, .. ctx.Store.Blocking], warnings);
        }

        IReadOnlyList<Violation> blocking =
        [
            .. ItemState(type, item),
            .. ItemHistory(type, item),
            .. Decisions(type, item),
            .. Hierarchy(def, ctx),
            .. Cycle(ctx, hierarchy),
            .. Uncommitted(ctx),
            .. Rollups.GateViolations(def, ctx, item.State),
            .. ctx.Store.Blocking,
        ];
        return new(blocking, [.. Untracked(type, item), .. Unfired(def, type, ctx), .. UnknownAssignee(type, item), .. UncommittedEffect(ctx), .. warnings]);
    }

    private static IEnumerable<Violation> ItemState(ItemTypeDefinition type, WorkItem item) =>
        type.IsDeclared(item.State)
            ? []
            : [new(ViolationCode.UndeclaredState, $"State '{item.State}' is not declared in type '{type.Name}'.", item.Id.Value)];

    private static IEnumerable<Violation> ItemHistory(ItemTypeDefinition type, WorkItem item)
    {
        var records = item.Transitions;
        if (records.Count > 0 && records[^1].To != item.State)
        {
            yield return Unreachable($"Last transition ends at '{records[^1].To}' but state is '{item.State}'.", item.Id.Value);
        }

        for (var i = 0; i < records.Count; i++)
        {
            var r = records[i];
            if (i > 0 && r.From != records[i - 1].To)
            {
                yield return Unreachable($"History step {i} starts at '{r.From}' but step {i - 1} ended at '{records[i - 1].To}'.", item.Id.Value);
            }

            var origin = History.OriginOf([.. records.Take(i)], r.From);
            if (!type.Transitions.Any(t => t.From == r.From && Reaches(t.Target, r.To, origin)))
            {
                yield return Unreachable($"History step {i} ({r.From} -> {r.To}) is not a declared transition.", item.Id.Value);
            }
        }
    }

    private static bool Reaches(TransitionTarget target, StateName to, StateName? origin) => target switch
    {
        TransitionTarget.State s => s.Name == to,
        TransitionTarget.ReturnToOrigin => origin == to,
        _ => false,
    };

    private static IEnumerable<Violation> Decisions(ItemTypeDefinition type, WorkItem item)
    {
        var parked = type.Park is { } park && item.State == park.Name;
        if (parked && item.PendingDecision is null)
        {
            yield return Unreachable($"Item is parked in '{item.State}' without a pending decision.", item.Id.Value);
        }

        if (!parked && item.PendingDecision is not null)
        {
            yield return Unreachable("Item has a pending decision but is not parked in its type's park state.", item.Id.Value);
        }
    }

    // The reader surfaces extra parent values as `parent` relations rather than picking one.
    private static IEnumerable<Violation> Hierarchy(WorkflowDefinition def, ItemContext ctx)
    {
        var item = ctx.Item;
        var parents = item.Relations.Where(r => r.Kind == RelationKind.Parent).Select(r => r.Target)
            .Prepend(item.Parent).OfType<WorkItemId>().Distinct().ToList();
        if (parents.Count > 1)
        {
            yield return IllegalChild($"Item has {parents.Count} parents: {string.Join(", ", parents)}.", item);
        }

        if (item.Parent is null)
        {
            yield break;
        }

        if (ctx.Parent is not { } parent)
        {
            yield return IllegalChild($"Parent '{item.Parent}' is missing.", item);
        }
        else if (!def.IsAllowedChild(parent.Type, item.Type))
        {
            yield return IllegalChild($"'{item.Type}' is not an allowed child of '{parent.Type}' ('{parent.Id}').", item);
        }
    }

    // One report per item: self-parent, revisit and over-depth are the same broken chain seen differently.
    private static IEnumerable<Violation> Cycle(ItemContext ctx, HierarchyOptions hierarchy)
    {
        var item = ctx.Item;
        var seen = new HashSet<WorkItemId> { item.Id };
        var revisit = item.Parent == item.Id ? item.Id : ctx.Ancestors.Select(a => a.Id).FirstOrDefault(id => !seen.Add(id));
        if (revisit is not null)
        {
            return [new(ViolationCode.HierarchyCycle, $"Ancestor walk revisits '{revisit}'.", item.Id.Value)];
        }

        return ctx.Ancestors.Count > hierarchy.MaxDepth
            ? [new(ViolationCode.HierarchyCycle, $"Ancestor chain exceeds max depth {hierarchy.MaxDepth}.", item.Id.Value)]
            : [];
    }

    // Without a parent there is no commit marker to look for; the missing parent is reported instead.
    private static IEnumerable<Violation> Uncommitted(ItemContext ctx) =>
        ctx.Item.Origin is { } origin && ctx.Parent is { } parent && !ItemContext.IsCommitted(ctx.Item, parent)
            ? [new(ViolationCode.UncommittedChild, $"Created by operation '{origin.Op}', which '{parent.Id}' never committed.", ctx.Item.Id.Value)]
            : [];

    // The cause's record carrying the effect's Op is its commit marker, as for children; a warning since the target's own state is legal.
    private static IEnumerable<Violation> UncommittedEffect(ItemContext ctx) =>
        ctx.Item.Transitions is [.., { Op: { } op, Cause: { } cause }] && ctx.Cause is { } item && item.Id == cause && item.Transitions.All(t => t.Op != op)
            ? [new(ViolationCode.UncommittedEffect, $"Moved by operation '{op}' of '{cause}', which '{cause}' never committed.", ctx.Item.Id.Value)]
            : [];

    private static IEnumerable<Violation> Unfired(WorkflowDefinition def, ItemTypeDefinition type, ItemContext ctx) =>
        def.Advances
            .Where(rule => rule.ParentType == type.Name
                && type.Transitions.Any(t => t.From == ctx.Item.State && t.Trigger == rule.Trigger && t.Roles.Contains(WorkflowRoles.Rollup))
                && Rollups.AdvanceHolds(def, ctx, rule))
            .Select(rule => new Violation(ViolationCode.UnfiredRollup, $"Unfired {Rollups.Describe(rule)}.", ctx.Item.Id.Value))
            .ToList();

    // Pre-existing items have no history; the first transition starts the chain.
    private static IEnumerable<Violation> Untracked(ItemTypeDefinition type, WorkItem item) =>
        item.Transitions.Count == 0 && item.State != type.Initial
            ? [new(ViolationCode.UntrackedHistory, $"No transitions recorded, but state is '{item.State}', not '{type.Initial}'.", item.Id.Value)]
            : [];

    // A warning, not blocking: blocking would stop assign from repairing it.
    private static IEnumerable<Violation> UnknownAssignee(ItemTypeDefinition type, WorkItem item) =>
        item.Assignee is { } role && !type.IsAssignable(role)
            ? [new(ViolationCode.UnknownAssignee, $"Assignee '{role}' owns no stage of type '{type.Name}'.", item.Id.Value)]
            : [];

    private static IEnumerable<Violation> MalformedLease(WorkItem item) =>
        item.MalformedLease is { } raw
            ? [new(ViolationCode.MalformedLease, $"Lease '{raw}' is unreadable; treated as unleased.", item.Id.Value)]
            : [];

    private static Violation IllegalChild(string message, WorkItem item) => new(ViolationCode.IllegalChild, message, item.Id.Value);

    private static Violation Unreachable(string message, string target) => new(ViolationCode.UnreachableState, message, target);
}
