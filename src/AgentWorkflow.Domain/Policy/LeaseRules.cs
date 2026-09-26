using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Domain.Policy;

// Expiry only makes an item stealable: the owner passes until someone else takes the lease.
internal static class LeaseRules
{
    public static bool IsForeignLive(Lease? lease, ActorId actor, DateTimeOffset now) =>
        lease is not null && lease.Owner != actor && lease.IsLive(now);

    public static Violation? Check(WorkItem item, ActorId actor, DateTimeOffset now) =>
        item.Lease?.Owner == actor ? null
        : IsForeignLive(item.Lease, actor, now)
            ? new(ViolationCode.LeaseHeld, $"Item '{item.Id}' is leased by '{item.Lease!.Owner}' until {item.Lease.Expires:O}.", item.Lease.Owner.Value)
            : new(ViolationCode.LeaseHeld, $"'{actor}' holds no lease on item '{item.Id}'; claim it first.", item.Id.Value);
}
