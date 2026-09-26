using AgentWorkflow.Application;
using AgentWorkflow.Domain.Policy;

namespace AgentWorkflow.Mcp;

// Set once at startup, after the role is checked against the definition.
public sealed class ActorContext : IActorContext
{
    private Actor? _actor;

    public Actor Actor => _actor ?? throw new InvalidOperationException("The session has not started.");

    public void Start(Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (Interlocked.CompareExchange(ref _actor, actor, null) is not null)
        {
            throw new InvalidOperationException("The session has already started.");
        }
    }
}
