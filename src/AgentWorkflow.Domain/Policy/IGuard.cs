using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Policy;

// Sync: inputs are pre-fetched into the context, so policy stays pure. Empty = pass.
public interface IGuard
{
    string Name { get; }

    IReadOnlyList<Violation> Check(GuardContext context);
}
