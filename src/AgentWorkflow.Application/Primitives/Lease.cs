namespace AgentWorkflow.Application.Primitives;

// Claimed is null for leases written before it was recorded, until their next renewal.
public sealed record Lease(ActorId Owner, DateTimeOffset Expires, DateTimeOffset? Claimed = null)
{
    public ActorId Owner { get; } = Owner ?? throw new ArgumentNullException(nameof(Owner));

    public bool IsLive(DateTimeOffset now) => now < Expires;

    // Renewal by the live holder keeps the first claim time, so hold time spans renewals. A lease without one gets
    // the renewal time: a lower bound beats no data.
    public static Lease Take(Lease? held, ActorId owner, DateTimeOffset now, TimeSpan duration) =>
        new(owner, now + duration, held is { } h && h.Owner == owner && h.IsLive(now) ? h.Claimed ?? now : now);
}
