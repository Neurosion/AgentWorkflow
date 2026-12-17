using AgentWorkflow.Application;
using AgentWorkflow.Application.Primitives;

namespace AgentWorkflow.Cli.Hosting;

// A flow's caller identity when no token carries one: the run's agents and the improve command act as an identity the host chose.
internal sealed class FixedActor(Actor actor) : IActorContext
{
    public Actor Actor => actor;
}
