namespace AgentWorkflow.Application.Ids;

// Token-less reservation retry (raise_flag). Full-jitter backoff spreads racing reservers apart.
public sealed class IdAllocationOptions
{
    public int MaxAttempts { get; set; } = 5;

    public TimeSpan BaseDelay { get; set; } = TimeSpan.FromMilliseconds(50);

    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(1);

    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (MaxAttempts < 1)
        {
            problems.Add($"{nameof(MaxAttempts)} must be at least 1.");
        }

        if (BaseDelay <= TimeSpan.Zero)
        {
            problems.Add($"{nameof(BaseDelay)} must be positive.");
        }
        else if (BaseDelay > MaxDelay)
        {
            problems.Add($"{nameof(MaxDelay)} must be at least {nameof(BaseDelay)}.");
        }

        return problems;
    }
}
