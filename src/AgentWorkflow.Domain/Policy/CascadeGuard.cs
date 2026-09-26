using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Policy;

// Rollup cascade after a submit: each item changes state at most once per operation, and at most MaxCascade
// items are written, so effects and advances can't loop. A refused step is skipped and reported, not failed.
public sealed record RollupOptions
{
    public static RollupOptions Default { get; } = new(8);

    public RollupOptions(int maxCascade)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCascade, 1);
        MaxCascade = maxCascade;
    }

    public int MaxCascade { get; }
}

public sealed class CascadeGuard
{
    private readonly RollupOptions _options;
    private readonly HashSet<WorkItemId> _visited;
    private int _writes;

    public CascadeGuard(RollupOptions options, WorkItemId submitted)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _visited = [submitted];
    }

    // Null admits the step (every item it would move) and counts it; otherwise the reason it is skipped.
    public Violation? Admit(IReadOnlyCollection<WorkItemId> moving)
    {
        ArgumentNullException.ThrowIfNull(moving);
        if (moving.FirstOrDefault(_visited.Contains) is { } revisit)
        {
            return new(ViolationCode.UnfiredRollup, $"'{revisit}' already changed state in this operation; step skipped.", revisit.Value);
        }

        if (_writes + moving.Count > _options.MaxCascade)
        {
            return new(ViolationCode.UnfiredRollup, $"Cascade would exceed {_options.MaxCascade} writes; step skipped.", null);
        }

        _visited.UnionWith(moving);
        _writes += moving.Count;
        return null;
    }
}
