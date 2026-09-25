using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

// Empty = ready. `dependencies` holds the pre-fetched items this task's item and task deps point at;
// a missing one counts as unmet (fail closed).
public static class TaskReadiness
{
    public static IReadOnlyList<Violation> Check(
        WorkflowDefinition def,
        StageDefinition stage,
        WorkItem item,
        PipelineTask task,
        IReadOnlyDictionary<WorkItemId, WorkItem> dependencies,
        ActorId actor,
        DateTimeOffset now)
    {
        var settings = stage.Tasks ?? throw new ArgumentException($"Stage '{stage.State}' is not a task stage.", nameof(stage));
        var violations = new List<Violation>();

        if (task.Status != settings.EntryStatus)
        {
            violations.Add(new(ViolationCode.Rejected, $"Task '{task.Id}' is '{task.Status}', not '{settings.EntryStatus}'.", task.Id.Value));
        }

        if (LeaseRules.IsForeignLive(task.Lease, actor, now))
        {
            violations.Add(new(ViolationCode.LeaseHeld, $"Task '{task.Id}' is leased by '{task.Lease!.Owner}' until {task.Lease.Expires:O}.", task.Lease.Owner.Value));
        }

        var itemDeps = item.Relations.Where(r => r.Kind == RelationKind.DependsOn).Select(r => r.Target)
            .Concat(task.DependsOn.Where(d => d.Task is null).Select(d => d.Item))
            .Distinct();
        foreach (var depId in itemDeps)
        {
            var status = dependencies.GetValueOrDefault(depId)?.State;
            if (status is null || !IsDone(def, status))
            {
                violations.Add(Unmet(depId.Value, status));
            }
        }

        foreach (var dep in task.DependsOn.Where(d => d.Task is not null))
        {
            var sameItem = dep.Item == item.Id;
            var status = (sameItem ? item : dependencies.GetValueOrDefault(dep.Item))?.Tasks.FirstOrDefault(t => t.Id == dep.Task)?.Status;
            var met = status is not null && (sameItem
                ? def.TaskStates.IsAtOrPast(status, settings.DependencyThreshold)
                : IsTaskDone(def, status));
            if (!met)
            {
                violations.Add(Unmet(dep.Task!.Value, status));
            }
        }

        return violations;
    }

    // The definition has no explicit "done": an item is done in a terminal state, a task at the last task status.
    private static bool IsDone(WorkflowDefinition def, StateName state) => def.StateOf(state)?.Kind == StateKind.Terminal;

    private static bool IsTaskDone(WorkflowDefinition def, StateName status) =>
        def.TaskStates.Statuses.Count > 0 && status == def.TaskStates.Statuses[^1];

    private static Violation Unmet(string dependency, StateName? status) =>
        new(ViolationCode.DependencyUnmet, $"Dependency '{dependency}' is '{status?.Value ?? "unknown"}'.", dependency);
}
