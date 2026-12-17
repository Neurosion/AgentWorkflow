using AgentWorkflow.Cli.Orchestration.Options;
using AgentWorkflow.Cli.Orchestration.Ports;

namespace AgentWorkflow.Cli.Orchestration.Policy;


// Escalated is logged when the scheduler parks an item for a human: the counter restarts at 0 once it is answered.
public enum Attempt { Advanced, NoChange, Failed, Escalated }

public enum ExitKind { Completed, Failed, CapReached, Stopped }

// Declaration order is the tie-break when caps are reached at the same instant.
public enum CapKind { WallClock, MaxTurns, MaxTokens }

// Fields: the item's stored fields as text (lists joined by ", "), for prompt `{field:<name>}`; empty when not read.
public sealed record ItemSnapshot(string Item, string State, IReadOnlyDictionary<string, string>? FieldValues = null)
{
    public IReadOnlyDictionary<string, string> Fields => FieldValues ?? new Dictionary<string, string>();
}

// Per-kind token split as the agent reported it; a null member was not reported. Never stored all-null: use a null TokenUsage.
public sealed record TokenUsage(long? Input, long? Output, long? CacheCreation, long? CacheRead);

// Null usage means unknown, never zero. Usage, StopReason and PromptChars are recorded only when the agent reported them.
public sealed record AgentExit(
    ExitKind Kind,
    CapKind? Cap = null,
    long? Tokens = null,
    int? Turns = null,
    string? Transcript = null,
    TokenUsage? Usage = null,
    string? StopReason = null,
    int? PromptChars = null);

public sealed record CapHit(CapKind Kind, DateTimeOffset At);

public static class RunPolicy
{
    // Store progress outranks the exit code: an agent that submitted and then crashed still advanced the item.
    public static Attempt Classify(ItemSnapshot before, ItemSnapshot after, AgentExit exit) =>
        before.State != after.State ? Attempt.Advanced
        : exit.Kind == ExitKind.Failed ? Attempt.Failed
        : Attempt.NoChange;

    // Whether the run's filter lets this candidate be considered at all; the scheduler and the dry run both ask.
    public static bool Admits(ScanCandidate candidate, FilterOptions filter)
    {
        if (filter.Items.Count > 0 && !filter.Items.Contains(candidate.Item, StringComparer.Ordinal))
        {
            return false;
        }

        if (filter.Types.Count > 0 && (candidate.Type is null || !filter.Types.Contains(candidate.Type, StringComparer.Ordinal)))
        {
            return false;
        }

        return filter.PriorityAtMost is not { } limit || candidate.Priority <= limit;
    }

    // The name of the run-wide cap that now forbids another launch, or null. Launch count is checked first.
    public static string? LaunchCapReached(RunOptions options, int launched, long tokens) =>
        options.MaxLaunches is { } maxLaunches && launched >= maxLaunches ? "MaxLaunches"
        : options.MaxTotalTokens is { } maxTokens && tokens >= maxTokens ? "MaxTotalTokens"
        : null;

    public static bool CanRetry(int attempts, RetryOptions options) => attempts < options.Max;

    // An unmapped role gets no slots, so the scheduler never launches for it.
    public static int FreeSlots(RunOptions options, string role, int runningInRole, int runningTotal)
    {
        if (!options.Roles.TryGetValue(role, out var mapping))
        {
            return 0;
        }

        var free = options.MaxConcurrent - runningTotal;
        if (mapping.MaxConcurrent is { } roleCap)
        {
            free = Math.Min(free, roleCap - runningInRole);
        }

        return Math.Max(free, 0);
    }

    public static CapKind? Exceeded(LimitOptions limits, TimeSpan elapsed, int? turns, long? tokens)
    {
        if (limits.WallClock is { } wall && elapsed >= wall)
        {
            return CapKind.WallClock;
        }

        if (limits.MaxTurns is { } maxTurns && turns >= maxTurns)
        {
            return CapKind.MaxTurns;
        }

        if (limits.MaxTokens is { } maxTokens && tokens >= maxTokens)
        {
            return CapKind.MaxTokens;
        }

        return null;
    }

    public static CapKind? FirstReached(IEnumerable<CapHit> hits) =>
        hits.OrderBy(h => h.At).ThenBy(h => h.Kind).Select(h => (CapKind?)h.Kind).FirstOrDefault();
}
