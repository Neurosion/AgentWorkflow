using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Policy;

public sealed class AllTasksAtGuard(StateName target) : IGuard
{
    public const string GuardName = "all-tasks-at";

    public string Name => GuardName;

    public IReadOnlyList<Violation> Check(GuardContext context)
    {
        var item = context.Item;
        // No vacuous pass: an item with no tasks has nothing to complete.
        if (item.Tasks.Count == 0)
        {
            return [new(ViolationCode.GuardFailed, $"Item has no tasks to reach '{target}'.", item.Id.Value)];
        }

        return item.Tasks
            .Where(t => !context.Definition.TaskStates.IsAtOrPast(t.Status, target))
            .Select(t => new Violation(ViolationCode.GuardFailed, $"Task '{t.Id}' is '{t.Status}', not yet '{target}'.", t.Id.Value))
            .ToList();
    }
}
