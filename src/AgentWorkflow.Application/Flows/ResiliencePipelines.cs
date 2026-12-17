using Polly.CircuitBreaker;
using static Polly.CircuitBreakerResiliencePipelineBuilderExtensions;
using static Polly.RetryResiliencePipelineBuilderExtensions;
using Polly.Retry;

namespace AgentWorkflow.Application.Flows;

// The one retry-then-breaker pipeline shape, built from FireRetryOptions. Callers say what to retry and what counts as a fault.
internal static class ResiliencePipelines
{
    // Retry (when RetryCount > 0) feeds the breaker: the breaker sees each attempt's result, so repeated faults open it.
    public static Polly.ResiliencePipeline<T> Build<T>(
        FireRetryOptions options,
        TimeProvider? clock,
        Func<Polly.Outcome<T>, bool> shouldRetry,
        Func<Polly.Outcome<T>, bool> isFault,
        Action<int, TimeSpan>? onRetry = null)
    {
        var builder = new Polly.ResiliencePipelineBuilder<T> { TimeProvider = clock ?? TimeProvider.System };
        if (options.RetryCount > 0)
        {
            builder.AddRetry(new RetryStrategyOptions<T>
            {
                ShouldHandle = args => ValueTask.FromResult(shouldRetry(args.Outcome)),
                MaxRetryAttempts = options.RetryCount,
                BackoffType = Polly.DelayBackoffType.Exponential,
                Delay = options.BaseDelay,
                MaxDelay = options.MaxDelay,
                UseJitter = options.Jitter,
                OnRetry = args =>
                {
                    onRetry?.Invoke(args.AttemptNumber, args.RetryDelay);
                    return ValueTask.CompletedTask;
                },
            });
        }

        builder.AddCircuitBreaker(new CircuitBreakerStrategyOptions<T>
        {
            ShouldHandle = args => ValueTask.FromResult(isFault(args.Outcome)),
            FailureRatio = options.BreakerFailureRatio,
            MinimumThroughput = options.BreakerMinimumThroughput,
            SamplingDuration = options.BreakerSamplingDuration,
            BreakDuration = options.BreakerBreakDuration,
        });
        return builder.Build();
    }
}
