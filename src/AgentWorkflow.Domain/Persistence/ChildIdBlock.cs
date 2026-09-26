using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Persistence;

// Per suffix, numbers [first, first + count) are this caller's; unused ones stay gaps, never reused.
public sealed record ChildIdBlock(IReadOnlyDictionary<string, int> FirstBySuffix, ConcurrencyToken ParentToken)
{
    public IReadOnlyDictionary<string, int> FirstBySuffix { get; } = FirstBySuffix ?? throw new ArgumentNullException(nameof(FirstBySuffix));

    public ConcurrencyToken ParentToken { get; } = ParentToken ?? throw new ArgumentNullException(nameof(ParentToken));
}
