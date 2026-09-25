using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

// Flags persisted state no legal transition sequence could produce; never repairs.
internal static class Reconciliation
{
    public static ReconcileReport Of(WorkflowDefinition def, WorkItem item)
    {
        var itemRecords = item.Transitions.Where(r => r.Task is null).ToList();
        IReadOnlyList<Violation> blocking =
        [
            .. ItemState(def, item),
            .. ItemHistory(def, item, itemRecords),
            .. Decisions(def, item),
            .. item.Tasks.SelectMany(t => Task(def, item, t)),
        ];
        IReadOnlyList<Violation> warnings =
        [
            .. Untracked(def, item, itemRecords),
            .. MalformedLeases(item),
        ];
        return new(blocking, warnings);
    }

    private static IEnumerable<Violation> ItemState(WorkflowDefinition def, WorkItem item) =>
        def.IsDeclared(item.State)
            ? []
            : [new(ViolationCode.UndeclaredState, $"State '{item.State}' is not declared.", item.Id.Value)];

    private static IEnumerable<Violation> ItemHistory(WorkflowDefinition def, WorkItem item, List<TransitionRecord> records)
    {
        if (records.Count > 0 && records[^1].To != item.State)
        {
            yield return Unreachable($"Last transition ends at '{records[^1].To}' but state is '{item.State}'.", item.Id.Value);
        }

        for (var i = 0; i < records.Count; i++)
        {
            var r = records[i];
            var origin = History.OriginOf(records[..i], r.From);
            if (!def.Transitions.Any(t => t.From == r.From && Reaches(t.Target, r.To, origin)))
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

    private static IEnumerable<Violation> Decisions(WorkflowDefinition def, WorkItem item)
    {
        var parked = item.State == def.Park.Name;
        if (parked && item.PendingDecision is null)
        {
            yield return Unreachable($"Item is parked in '{item.State}' without a pending decision.", item.Id.Value);
        }

        if (!parked && item.PendingDecision is not null)
        {
            yield return Unreachable($"Item has a pending decision but is not parked in '{def.Park.Name}'.", item.Id.Value);
        }
    }

    // Task moves aren't declared per transition, so legality is: both statuses declared and different.
    private static IEnumerable<Violation> Task(WorkflowDefinition def, WorkItem item, PipelineTask task)
    {
        var states = def.TaskStates;
        if (!states.Contains(task.Status))
        {
            yield return new(ViolationCode.UndeclaredState, $"Task status '{task.Status}' is not declared.", task.Id.Value);
        }

        var records = item.Transitions.Where(r => r.Task == task.Id).ToList();
        if (records.Count > 0 && records[^1].To != task.Status)
        {
            yield return Unreachable($"Last task transition ends at '{records[^1].To}' but status is '{task.Status}'.", task.Id.Value);
        }

        foreach (var r in records.Where(r => r.From == r.To || !states.Contains(r.From) || !states.Contains(r.To)))
        {
            yield return Unreachable($"Task step {r.From} -> {r.To} is not a legal task move.", task.Id.Value);
        }
    }

    // Pre-existing items have no history; the first transition starts the chain.
    private static IEnumerable<Violation> Untracked(WorkflowDefinition def, WorkItem item, List<TransitionRecord> records) =>
        records.Count == 0 && item.State != def.Initial
            ? [new(ViolationCode.UntrackedHistory, $"No transitions recorded, but state is '{item.State}', not '{def.Initial}'.", item.Id.Value)]
            : [];

    private static IEnumerable<Violation> MalformedLeases(WorkItem item) =>
        new[] { (Raw: item.MalformedLease, Target: item.Id.Value) }
            .Concat(item.Tasks.Select(t => (Raw: t.MalformedLease, Target: t.Id.Value)))
            .Where(x => x.Raw is not null)
            .Select(x => new Violation(ViolationCode.MalformedLease, $"Lease '{x.Raw}' is unreadable; treated as unleased.", x.Target));

    private static Violation Unreachable(string message, string target) => new(ViolationCode.UnreachableState, message, target);
}
