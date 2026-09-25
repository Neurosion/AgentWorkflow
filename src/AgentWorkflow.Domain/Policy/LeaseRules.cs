using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

// Expiry only makes a unit stealable: the owner passes until someone else takes the lease.
internal static class LeaseRules
{
    public static bool IsForeignLive(Lease? lease, ActorId actor, DateTimeOffset now) =>
        lease is not null && lease.Owner != actor && lease.IsLive(now);

    public static Violation? Check(StageDefinition stage, WorkItem item, ActorId actor, DateTimeOffset now) =>
        stage.Unit == WorkUnit.Task ? CheckTask(item, actor) : CheckItem(item, actor, now);

    private static Violation? CheckItem(WorkItem item, ActorId actor, DateTimeOffset now) =>
        item.Lease?.Owner == actor ? null
        : IsForeignLive(item.Lease, actor, now)
            ? new(ViolationCode.LeaseHeld, $"Item '{item.Id}' is leased by '{item.Lease!.Owner}' until {item.Lease.Expires:O}.", item.Lease.Owner.Value)
            : new(ViolationCode.LeaseHeld, $"'{actor}' holds no lease on item '{item.Id}'; claim it first.", item.Id.Value);

    private static Violation? CheckTask(WorkItem item, ActorId actor) =>
        item.Tasks.Any(t => t.Lease?.Owner == actor)
            ? null
            : new(ViolationCode.LeaseHeld, $"'{actor}' holds no task lease on item '{item.Id}'; claim a task first.", item.Id.Value);
}
