using AgentWorkflow.Application.Flows;
using AgentWorkflow.Cli.Improve;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Improve;

public sealed class ImproveRetryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly FireRetryOptions Policy = new() { RetryCount = 2, BaseDelay = TimeSpan.FromMilliseconds(100), MaxDelay = TimeSpan.FromMilliseconds(150) };

    private static Violation Failure(string code) => new(code, "m", "t");

    [Fact]
    public async Task A_lost_race_then_success_returns_the_result_after_doubling_waits_up_to_the_cap()
    {
        var sleeps = new List<TimeSpan>();
        var calls = 0;
        var retry = new ImproveRetry(Policy, (wait, _) => { sleeps.Add(wait); return Task.CompletedTask; });

        var result = await retry.RunAsync(() =>
        {
            calls++;
            return Task.FromResult(calls < 3 ? Outcome.Fail<string>(Failure(PlanCodes.PlanContended)) : Outcome.Ok("done"));
        }, Ct);

        result.Value.ShouldBe("done");
        calls.ShouldBe(3);
        sleeps.ShouldBe([TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(150)]);
    }

    [Fact]
    public async Task A_lost_race_past_the_limit_returns_the_last_failure()
    {
        var calls = 0;
        var retry = new ImproveRetry(Policy, (_, _) => Task.CompletedTask);

        var result = await retry.RunAsync(() =>
        {
            calls++;
            return Task.FromResult(Outcome.Fail<string>(Failure(PlanCodes.StaleToken)));
        }, Ct);

        result.IsOk.ShouldBeFalse();
        result.Violation!.Code.ShouldBe(PlanCodes.StaleToken);
        calls.ShouldBe(3);
    }

    [Fact]
    public async Task Any_other_refusal_returns_at_once_without_waiting()
    {
        var sleeps = 0;
        var calls = 0;
        var retry = new ImproveRetry(Policy, (_, _) => { sleeps++; return Task.CompletedTask; });

        var result = await retry.RunAsync(() =>
        {
            calls++;
            return Task.FromResult(Outcome.Fail<string>(Failure(ViolationCode.IllegalTransition)));
        }, Ct);

        result.Violation!.Code.ShouldBe(ViolationCode.IllegalTransition);
        calls.ShouldBe(1);
        sleeps.ShouldBe(0);
    }

    // Engine:Retry counts retries after the first attempt, so RetryCount 0 is one attempt and RetryCount n is n + 1.
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(5, 6)]
    public async Task The_retry_count_is_retries_after_the_first_attempt_as_in_the_engine(int retryCount, int expectedCalls)
    {
        var calls = 0;
        var sleeps = 0;
        var retry = new ImproveRetry(new FireRetryOptions { RetryCount = retryCount }, (_, _) => { sleeps++; return Task.CompletedTask; });

        await retry.RunAsync(() =>
        {
            calls++;
            return Task.FromResult(Outcome.Fail<string>(Failure(PlanCodes.PlanContended)));
        }, Ct);

        calls.ShouldBe(expectedCalls);
        sleeps.ShouldBe(retryCount);
    }
}
