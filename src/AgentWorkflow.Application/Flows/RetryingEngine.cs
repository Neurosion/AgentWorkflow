using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using Microsoft.Extensions.Configuration;
using Polly.CircuitBreaker;

namespace AgentWorkflow.Application.Flows;

// Retry and breaker policy for Fire. Core only classifies (PlanCodes.IsLostRace); the policy lives here because Application is
// the one project allowed a resilience package. Core and Stores stay dependency-free.
public sealed record FireRetryOptions
{
    public const string Section = "Engine:Retry";

    // Settings absent from the section keep their defaults.
    public static FireRetryOptions From(IConfiguration config) =>
        config.GetSection(Section).Get<FireRetryOptions>() ?? new FireRetryOptions();

    // Retries after the first attempt. 0 = one attempt, no waiting.
    public int RetryCount { get; init; } = 5;

    // First wait; doubles each retry up to MaxDelay.
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromMilliseconds(10);

    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(2);

    // Spreads waits so two contending writers do not retry in step.
    public bool Jitter { get; init; } = true;

    // The breaker opens when this share of calls in the sampling window hit a store fault, once at least MinimumThroughput calls ran.
    public double BreakerFailureRatio { get; init; } = 0.5;

    public int BreakerMinimumThroughput { get; init; } = 10;

    public TimeSpan BreakerSamplingDuration { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan BreakerBreakDuration { get; init; } = TimeSpan.FromSeconds(15);
}

public sealed class RetryingEngine : IMovesEngine, IPreviewEngine
{
    public const string CircuitOpen = "circuit-open";

    private readonly IMovesEngine _inner;
    private readonly Polly.ResiliencePipeline<Outcome<FireResult>> _pipeline;

    // onRetry sees the attempt number (0 = first retry) and the wait about to happen.
    public RetryingEngine(IMovesEngine inner, FireRetryOptions options, TimeProvider? clock = null, Action<int, TimeSpan>? onRetry = null)
    {
        _inner = inner;
        _pipeline = ResiliencePipelines.Build<Outcome<FireResult>>(
            options,
            clock,
            o => o.Result is { IsOk: false } r && PlanCodes.IsLostRace(r.Violation!),
            o => o.Result is { IsOk: false } r && IsStoreFault(r.Violation!),
            onRetry);
    }

    // A write may have happened or the store misbehaved. Not retried; repeated ones pause writes. A rolled-back run caused by a lost race is not a fault.
    private static bool IsStoreFault(Violation v) =>
        !PlanCodes.IsLostRace(v) && v.Code is PlanCodes.ApplyFailed or PlanCodes.RolledBack or "rollback-incomplete" or "rollback-unavailable" or ViolationCode.StoreUnavailable;

    public async Task<Outcome<FireResult>> Fire(Event @event, CancellationToken ct = default)
    {
        try
        {
            return await _pipeline.ExecuteAsync(async token => await _inner.Fire(@event, token), ct);
        }
        catch (BrokenCircuitException)
        {
            return Outcome<FireResult>.Fail(CircuitOpen, "Writes are paused after repeated store faults; try again shortly.");
        }
    }

    public Task<Outcome<IReadOnlyList<AvailableMove>>> Available(
        string itemId, string role, IReadOnlyDictionary<string, object?> data, CancellationToken ct) =>
        _inner.Available(itemId, role, data, ct);

    public Task<Outcome<IReadOnlyList<MoveExplanation>>> Explain(
        string itemId, string role, IReadOnlyDictionary<string, object?> data, CancellationToken ct) =>
        _inner.Explain(itemId, role, data, ct);

    public Task<Outcome<FireResult>> Preview(Event @event, CancellationToken ct = default, bool runBefore = true) =>
        _inner is IPreviewEngine preview
            ? preview.Preview(@event, ct, runBefore)
            : Task.FromResult(Outcome<FireResult>.Fail("preview-unsupported", "The engine cannot plan without writing."));
}
