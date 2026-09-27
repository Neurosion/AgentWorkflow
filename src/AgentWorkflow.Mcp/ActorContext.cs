using AgentWorkflow.Application;
using AgentWorkflow.Domain.Policy;

namespace AgentWorkflow.Mcp;

// Fixed before the host is built, after the role is checked against the definition.
public sealed record ActorContext(Actor Actor) : IActorContext;
