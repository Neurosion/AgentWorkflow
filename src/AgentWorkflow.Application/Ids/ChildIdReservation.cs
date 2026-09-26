using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Application.Ids;

// The only automatic retry: a token-less reservation re-applies no caller data, just re-reads the counter.
// With a caller token the plan behind it is stale on 412, so that fails at once.
public sealed class ChildIdReservation
{
    private readonly IChildIdAllocator _allocator;
    private readonly IdAllocationOptions _options;
    private readonly TimeProvider _time;
    private readonly Random _random;

    public ChildIdReservation(IChildIdAllocator allocator, IdAllocationOptions options, TimeProvider time, Random random)
    {
        _allocator = allocator ?? throw new ArgumentNullException(nameof(allocator));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _random = random ?? throw new ArgumentNullException(nameof(random));
        if (options.Problems() is { Count: > 0 } problems)
        {
            throw new ArgumentException(string.Join(" ", problems), nameof(options));
        }
    }

    public async Task<Outcome<ChildIdBlock>> ReserveAsync(
        WorkItemId parent, IReadOnlyDictionary<string, int> countBySuffix, ConcurrencyToken? expected, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (expected is not null)
        {
            return await _allocator.ReserveAsync(parent, countBySuffix, expected, ct);
        }

        for (var attempt = 1; ; attempt++)
        {
            var outcome = await _allocator.ReserveAsync(parent, countBySuffix, null, ct);
            if (!IsStale(outcome))
            {
                return outcome;
            }

            if (attempt >= _options.MaxAttempts)
            {
                return Outcome.Fail<ChildIdBlock>(new Violation(
                    ViolationCode.PreconditionFailed,
                    $"Could not reserve child ids on '{parent}' after {attempt} attempts: it kept changing.",
                    parent.Value));
            }

            await Task.Delay(Backoff(attempt), _time, ct);
        }
    }

    private static bool IsStale(Outcome<ChildIdBlock> outcome) =>
        outcome is Outcome<ChildIdBlock>.Failed failed && failed.Violations.Any(v => v.Code == ViolationCode.PreconditionFailed);

    // In double: BaseDelay × 2^n overflows TimeSpan long before MaxAttempts looks unreasonable.
    private TimeSpan Backoff(int attempt)
    {
        var cap = Math.Min(_options.MaxDelay.Ticks, _options.BaseDelay.Ticks * Math.Pow(2, attempt - 1));
        double share;
        lock (_random)
        {
            share = _random.NextDouble();
        }

        return TimeSpan.FromTicks((long)(cap * share));
    }
}
