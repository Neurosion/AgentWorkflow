using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Policy;

public sealed record Actor(ActorId Id, RoleName Role);
