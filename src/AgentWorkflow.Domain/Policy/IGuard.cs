using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Policy;

// Sync: inputs are pre-fetched into the context, so policy stays pure. Empty = pass.
public interface IGuard
{
    string Name { get; }

    // False only when the guard reads nothing but the stored item, so it can be judged before any output exists.
    bool ReadsOutput => true;

    IReadOnlyList<Violation> Check(GuardContext context);
}
