using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

// Binds a definition's guard reference (name + args) to a guard.
public interface IGuardResolver
{
    IGuard Resolve(GuardRef guard);
}
