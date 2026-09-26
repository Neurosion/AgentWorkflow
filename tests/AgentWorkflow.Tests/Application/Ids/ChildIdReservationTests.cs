using AgentWorkflow.Application.Ids;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Application.Ids;

// TP-310 (single attempt with token), TP-311 (token-less retry)
public class ChildIdReservationTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly WorkItemId Parent = new("AW-US-1");
    private static readonly IReadOnlyDictionary<string, int> OneFlag = new Dictionary<string, int> { ["F"] = 1 };
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(100);

    private readonly IChildIdAllocator _allocator = Substitute.For<IChildIdAllocator>();
    private readonly FakeTimeProvider _time = new();
    private readonly SemaphoreSlim _called = new(0);
    private int _calls;

    private static readonly Outcome<ChildIdBlock> Stale =
        Outcome.Fail<ChildIdBlock>(new Violation(ViolationCode.PreconditionFailed, "changed", Parent.Value));

    private static readonly Outcome<ChildIdBlock> Reserved =
        Outcome.Ok(new ChildIdBlock(new Dictionary<string, int> { ["F"] = 36 }, new ConcurrencyToken("v2")));

    private ChildIdReservation Reservation(double jitter = 1, int maxAttempts = 5) =>
        new(_allocator, new IdAllocationOptions { MaxAttempts = maxAttempts }, _time, new FixedRandom(jitter));

    // Calls 1..staleCount answer 412; later calls succeed.
    private void StaleFor(int staleCount) =>
        _allocator.ReserveAsync(Parent, OneFlag, null, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            var call = Interlocked.Increment(ref _calls);
            _called.Release();
            return Task.FromResult(call <= staleCount ? Stale : Reserved);
        });

    [Fact]
    public async Task With_token_is_one_attempt_and_stale_is_precondition_failed()
    {
        var token = new ConcurrencyToken("v1");
        _allocator.ReserveAsync(Parent, OneFlag, token, Arg.Any<CancellationToken>()).Returns(Stale);

        var outcome = await Reservation().ReserveAsync(Parent, OneFlag, token, Ct);

        outcome.ShouldBe(Stale);
        await _allocator.Received(1).ReserveAsync(Arg.Any<WorkItemId>(), Arg.Any<IReadOnlyDictionary<string, int>>(), Arg.Any<ConcurrencyToken?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task With_token_success_passes_the_block_through()
    {
        var token = new ConcurrencyToken("v1");
        _allocator.ReserveAsync(Parent, OneFlag, token, Arg.Any<CancellationToken>()).Returns(Reserved);

        (await Reservation().ReserveAsync(Parent, OneFlag, token, Ct)).ShouldBe(Reserved);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Without_token_retries_stale_reads_until_success_below_max_attempts(int stale)
    {
        StaleFor(stale);
        var reserving = Reservation(jitter: 1).ReserveAsync(Parent, OneFlag, null, Ct);

        for (var attempt = 1; attempt <= stale; attempt++)
        {
            (await _called.WaitAsync(Settle * 50, Ct)).ShouldBeTrue();
            _time.Advance(Cap(attempt));
        }

        (await reserving).ShouldBe(Reserved);
        _calls.ShouldBe(stale + 1);
    }

    [Fact]
    public async Task Exhausted_is_precondition_failed_naming_parent_and_attempts_without_a_final_sleep()
    {
        StaleFor(int.MaxValue);
        var reserving = Reservation(jitter: 1).ReserveAsync(Parent, OneFlag, null, Ct);

        for (var attempt = 1; attempt < 5; attempt++)
        {
            (await _called.WaitAsync(Settle * 50, Ct)).ShouldBeTrue();
            _time.Advance(Cap(attempt));
        }

        // The fifth attempt fails and returns with no further time passing.
        var failed = (await reserving.WaitAsync(Settle * 50, Ct)).ShouldBeOfType<Outcome<ChildIdBlock>.Failed>();
        var violation = failed.Violations.ShouldHaveSingleItem();
        violation.Code.ShouldBe(ViolationCode.PreconditionFailed);
        violation.Target.ShouldBe(Parent.Value);
        violation.Message.ShouldContain(Parent.Value);
        violation.Message.ShouldContain("5 attempts");
        _calls.ShouldBe(5);
    }

    // Full jitter: delay = cap × random, cap = min(MaxDelay, BaseDelay × 2^(i−1)); cap 1 s from attempt 6.
    [Theory]
    [InlineData(1, 0.5)]
    [InlineData(3, 0.25)]
    [InlineData(6, 0.9)]
    [InlineData(7, 1.0)]
    public async Task Each_delay_is_the_jittered_share_of_the_capped_exponential(int attempt, double jitter)
    {
        StaleFor(attempt);
        var reserving = Reservation(jitter, maxAttempts: 10).ReserveAsync(Parent, OneFlag, null, Ct);
        for (var i = 1; i < attempt; i++)
        {
            (await _called.WaitAsync(Settle * 50, Ct)).ShouldBeTrue();
            _time.Advance(Cap(i));
        }

        (await _called.WaitAsync(Settle * 50, Ct)).ShouldBeTrue();
        var delay = Cap(attempt) * jitter;
        delay.ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(1));

        _time.Advance(delay - TimeSpan.FromTicks(1));
        (await _called.WaitAsync(Settle, Ct)).ShouldBeFalse();
        _time.Advance(TimeSpan.FromTicks(1));
        (await _called.WaitAsync(Settle * 50, Ct)).ShouldBeTrue();

        (await reserving).ShouldBe(Reserved);
    }

    [Fact]
    public async Task Other_failures_are_returned_without_retry()
    {
        var legacy = Outcome.Fail<ChildIdBlock>(new Violation(ViolationCode.LegacyFormat, "legacy", Parent.Value));
        _allocator.ReserveAsync(Parent, OneFlag, null, Arg.Any<CancellationToken>()).Returns(legacy);

        (await Reservation().ReserveAsync(Parent, OneFlag, null, Ct)).ShouldBe(legacy);
        await _allocator.Received(1).ReserveAsync(Arg.Any<WorkItemId>(), Arg.Any<IReadOnlyDictionary<string, int>>(), Arg.Any<ConcurrencyToken?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Invalid_options_are_refused() =>
        Should.Throw<ArgumentException>(() => new ChildIdReservation(_allocator, new IdAllocationOptions { MaxAttempts = 0 }, _time, new Random(1)));

    private static TimeSpan Cap(int attempt) =>
        TimeSpan.FromTicks((long)Math.Min(TimeSpan.FromSeconds(1).Ticks, TimeSpan.FromMilliseconds(50).Ticks * Math.Pow(2, attempt - 1)));

    private sealed class FixedRandom(double value) : Random
    {
        public override double NextDouble() => value;
    }
}
