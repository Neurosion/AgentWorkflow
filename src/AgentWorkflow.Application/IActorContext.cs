using AgentWorkflow.Domain.Policy;

namespace AgentWorkflow.Application;

// The session's actor: one server entry per role, fixed at startup.
public interface IActorContext
{
    Actor Actor { get; }
}
