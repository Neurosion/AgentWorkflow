namespace AgentWorkflow.Domain.Primitives;

public sealed record Lease(ActorId Owner, DateTimeOffset Expires)
{
    public ActorId Owner { get; } = Owner ?? throw new ArgumentNullException(nameof(Owner));

    public bool IsLive(DateTimeOffset now) => now < Expires;
}
