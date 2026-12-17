using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;

namespace AgentWorkflow.Cli.Improve;

// Re-runs a read-then-write step when a competing writer won the race. The engine retries the single write itself; this covers
// the step around it (look for an existing improvement, then file one), which must start again from the read. Same policy as the engine's: Engine:Retry.
public sealed class ImproveRetry(FireRetryOptions options, Func<TimeSpan, CancellationToken, Task> delay)
{
    public async Task<Outcome<T>> RunAsync<T>(Func<Task<Outcome<T>>> step, CancellationToken ct)
    {
        var wait = options.BaseDelay;
        for (var attempt = 0; ; attempt++)
        {
            var outcome = await step();
            if (outcome.IsOk || !PlanCodes.IsLostRace(outcome.Violation!) || attempt >= options.RetryCount)
            {
                return outcome;
            }

            await delay(wait, ct);
            wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, options.MaxDelay.Ticks));
        }
    }
}
