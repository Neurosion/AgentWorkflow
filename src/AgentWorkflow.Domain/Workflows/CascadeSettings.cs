namespace AgentWorkflow.Domain.Workflows;

// Bound on one operation's planned state changes (the submitted item's, its effects' and every advance's); a plan
// that needs more is refused whole.
public sealed record CascadeSettings
{
    public static CascadeSettings Default { get; } = new(50);

    public CascadeSettings(int maxSteps)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSteps, 1);
        MaxSteps = maxSteps;
    }

    public int MaxSteps { get; }
}
