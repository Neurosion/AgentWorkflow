using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// What a plan does, in the terms a caller reports: net state changes of existing items and the ids of the items it creates.
internal static class PlanChanges
{
    public static IReadOnlyList<StateChange> Of(Plan plan)
    {
        var before = plan.PreImages.Where(p => p.Before is not null).ToDictionary(p => p.ItemId, p => p.Before!.State, StringComparer.Ordinal);
        var changes = new List<StateChange>();
        foreach (var step in plan.Steps.Where(s => !PlanLeaseOps.IsCreate(s)))
            if (step.Ops.OfType<SetState>().LastOrDefault() is { } set && before.TryGetValue(step.ItemId, out var from) && from != set.State)
                changes.Add(new StateChange(step.ItemId, from, set.State));
        return changes;
    }

    public static IReadOnlyList<string> Created(Plan plan) => [.. plan.Steps.Where(PlanLeaseOps.IsCreate).Select(s => s.ItemId)];
}
