using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

// Flags persisted state no legal transition sequence could produce; never repairs.
internal static class Reconciliation
{
    public static ReconcileReport Of(WorkflowDefinition def, WorkItem item)
    {
        IReadOnlyList<Violation> warnings = [.. MalformedLease(item)];
        if (def.TypeOf(item.Type) is not Outcome<ItemTypeDefinition>.Ok { Value: var type })
        {
            return new([new(ViolationCode.UndeclaredType, $"Type '{item.Type}' is not declared.", item.Id.Value)], warnings);
        }

        IReadOnlyList<Violation> blocking =
        [
            .. ItemState(type, item),
            .. ItemHistory(type, item),
            .. Decisions(type, item),
        ];
        return new(blocking, [.. Untracked(type, item), .. warnings]);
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

    // Pre-existing items have no history; the first transition starts the chain.
    private static IEnumerable<Violation> Untracked(ItemTypeDefinition type, WorkItem item) =>
        item.Transitions.Count == 0 && item.State != type.Initial
            ? [new(ViolationCode.UntrackedHistory, $"No transitions recorded, but state is '{item.State}', not '{type.Initial}'.", item.Id.Value)]
            : [];

    private static IEnumerable<Violation> MalformedLease(WorkItem item) =>
        item.MalformedLease is { } raw
            ? [new(ViolationCode.MalformedLease, $"Lease '{raw}' is unreadable; treated as unleased.", item.Id.Value)]
            : [];

    private static Violation Unreachable(string message, string target) => new(ViolationCode.UnreachableState, message, target);
}
