using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using AgentWorkflow.Mcp.Composition;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using AgentWorkflow.Application.Flows;

namespace AgentWorkflow.Tests.Mcp.Composition;

// RetryingEngine owns the retry policy for Fire: lost races (PlanCodes.IsLostRace) are retried with backoff, store faults feed a breaker.
// The inner engine is scripted; time is a FakeTimeProvider that a pump advances while the call waits.
public sealed class RetryingEngineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Event Go = new("submit", "i1", "human", new Dictionary<string, object?>());

    private static readonly Outcome<FireResult> Done = Outcome.Ok(new FireResult([], 1, []));

    private static Outcome<FireResult> Fail(string code) => Outcome<FireResult>.Fail(code, code);

    private static FireRetryOptions Options(int retries = 5, bool jitter = false) => new()
    {
        RetryCount = retries,
        BaseDelay = TimeSpan.FromMilliseconds(100),
        MaxDelay = TimeSpan.FromSeconds(1),
        Jitter = jitter,
        BreakerMinimumThroughput = 2,
        BreakerFailureRatio = 0.5,
        BreakerSamplingDuration = TimeSpan.FromSeconds(30),
        BreakerBreakDuration = TimeSpan.FromSeconds(15),
    };

    private sealed class Scripted(params Outcome<FireResult>[] script) : IMovesEngine
    {
        private int _calls;

        public int Calls => _calls;

        public Task<Outcome<FireResult>> Fire(Event @event, CancellationToken ct = default)
        {
            var n = Interlocked.Increment(ref _calls) - 1;
            return Task.FromResult(script[Math.Min(n, script.Length - 1)]);
        }

        public Task<Outcome<IReadOnlyList<AvailableMove>>> Available(
            string itemId, string role, IReadOnlyDictionary<string, object?> data, CancellationToken ct) =>
            Task.FromResult(Outcome.Ok<IReadOnlyList<AvailableMove>>([]));

        public Task<Outcome<IReadOnlyList<MoveExplanation>>> Explain(
            string itemId, string role, IReadOnlyDictionary<string, object?> data, CancellationToken ct) =>
            Task.FromResult(Outcome.Ok<IReadOnlyList<MoveExplanation>>([]));
    }

    private static async Task<T> Pump<T>(Task<T> task, FakeTimeProvider time)
    {
        while (!task.IsCompleted)
        {
            time.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Yield();
        }

        return await task;
    }

    private static (RetryingEngine Engine, List<TimeSpan> Waits, FakeTimeProvider Time) Build(IMovesEngine inner, FireRetryOptions options)
    {
        var time = new FakeTimeProvider();
        var waits = new List<TimeSpan>();
        return (new RetryingEngine(inner, options, time, (_, d) => waits.Add(d)), waits, time);
    }

    [Theory]
    [InlineData("plan-contended")]
    [InlineData("plan-stale")]
    [InlineData("plan-pending")]
    public async Task A_lost_race_is_retried_until_it_wins(string code)
    {
        var inner = new Scripted(Fail(code), Fail(code), Done);
        var (engine, waits, time) = Build(inner, Options());

        var fired = await Pump(engine.Fire(Go, Ct), time);

        fired.IsOk.ShouldBeTrue();
        inner.Calls.ShouldBe(3);
        waits.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_rolled_back_run_caused_by_a_stale_token_is_retried()
    {
        var stale = Outcome<FireResult>.Fail(PlanCodes.RolledBackAfter(new Violation("apply-failed", "Item 'i2': stale-token: moved")));
        var inner = new Scripted(stale, Done);
        var (engine, _, time) = Build(inner, Options());

        (await Pump(engine.Fire(Go, Ct), time)).IsOk.ShouldBeTrue();
        inner.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task Exhausted_retries_return_the_last_violation_after_exactly_N_waits()
    {
        var inner = new Scripted(Fail("plan-contended"));
        var (engine, waits, time) = Build(inner, Options(retries: 3));

        var fired = await Pump(engine.Fire(Go, Ct), time);

        fired.Violation!.Code.ShouldBe("plan-contended");
        inner.Calls.ShouldBe(4);
        waits.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Zero_retries_is_one_attempt_and_never_waits()
    {
        var inner = new Scripted(Fail("plan-contended"));
        var (engine, waits, time) = Build(inner, Options(retries: 0));

        (await Pump(engine.Fire(Go, Ct), time)).Violation!.Code.ShouldBe("plan-contended");

        inner.Calls.ShouldBe(1);
        waits.ShouldBeEmpty();
    }

    [Fact]
    public async Task Without_jitter_the_backoff_doubles_up_to_the_cap()
    {
        var inner = new Scripted(Fail("plan-contended"));
        var (engine, waits, time) = Build(inner, Options(retries: 6));

        await Pump(engine.Fire(Go, Ct), time);

        waits.ShouldBe(
        [
            TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(400),
            TimeSpan.FromMilliseconds(800), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1),
        ]);
    }

    [Fact]
    public async Task With_jitter_every_wait_is_positive_and_within_the_cap()
    {
        var inner = new Scripted(Fail("plan-contended"));
        var (engine, waits, time) = Build(inner, Options(retries: 6, jitter: true));

        await Pump(engine.Fire(Go, Ct), time);

        waits.Count.ShouldBe(6);
        waits.ShouldAllBe(w => w > TimeSpan.Zero && w <= TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("no-action")]
    [InlineData("guard-failed")]
    [InlineData("rolled-back")]
    [InlineData("rollback-incomplete")]
    [InlineData("apply-failed")]
    public async Task Other_violations_return_at_once(string code)
    {
        var inner = new Scripted(Fail(code));
        var (engine, waits, time) = Build(inner, Options());

        (await Pump(engine.Fire(Go, Ct), time)).Violation!.Code.ShouldBe(code);

        inner.Calls.ShouldBe(1);
        waits.ShouldBeEmpty();
    }

    [Fact]
    public async Task Cancelling_during_a_wait_propagates()
    {
        var inner = new Scripted(Fail("plan-contended"));
        var (engine, _, _) = Build(inner, Options());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var call = engine.Fire(Go, cts.Token);
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => call);
    }

    [Fact]
    public async Task Repeated_store_faults_open_the_breaker_and_calls_stop_reaching_the_engine()
    {
        var inner = new Scripted(Fail("apply-failed"));
        var (engine, _, time) = Build(inner, Options());

        await Pump(engine.Fire(Go, Ct), time);
        await Pump(engine.Fire(Go, Ct), time);
        var open = await Pump(engine.Fire(Go, Ct), time);

        open.Violation!.Code.ShouldBe(RetryingEngine.CircuitOpen);
        inner.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task The_breaker_lets_a_probe_through_after_the_break_and_closes_on_success()
    {
        var inner = new Scripted(Fail("apply-failed"), Fail("apply-failed"), Done);
        var (engine, _, time) = Build(inner, Options());
        await Pump(engine.Fire(Go, Ct), time);
        await Pump(engine.Fire(Go, Ct), time);
        (await Pump(engine.Fire(Go, Ct), time)).Violation!.Code.ShouldBe(RetryingEngine.CircuitOpen);

        time.Advance(TimeSpan.FromSeconds(16));
        var probe = await Pump(engine.Fire(Go, Ct), time);
        var after = await Pump(engine.Fire(Go, Ct), time);

        probe.IsOk.ShouldBeTrue();
        after.IsOk.ShouldBeTrue();
        inner.Calls.ShouldBe(4);
    }

    [Fact]
    public async Task Ordinary_refusals_never_open_the_breaker()
    {
        var inner = new Scripted(Fail("no-action"));
        var (engine, _, time) = Build(inner, Options());

        for (var i = 0; i < 6; i++) (await Pump(engine.Fire(Go, Ct), time)).Violation!.Code.ShouldBe("no-action");

        inner.Calls.ShouldBe(6);
    }

    [Fact]
    public async Task Available_passes_straight_through()
    {
        var inner = new Scripted(Done);
        var (engine, _, _) = Build(inner, Options());

        (await engine.Available("i1", "human", new Dictionary<string, object?>(), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public void Options_read_from_the_engine_retry_section_and_keep_defaults_for_the_rest()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Engine:Retry:RetryCount"] = "2",
            ["Engine:Retry:BaseDelay"] = "00:00:00.250",
            ["Engine:Retry:Jitter"] = "false",
        }).Build();

        var options = FireRetryOptions.From(config);

        options.RetryCount.ShouldBe(2);
        options.BaseDelay.ShouldBe(TimeSpan.FromMilliseconds(250));
        options.Jitter.ShouldBeFalse();
        options.MaxDelay.ShouldBe(new FireRetryOptions().MaxDelay);
        FireRetryOptions.From(new ConfigurationBuilder().Build()).ShouldBe(new FireRetryOptions());
    }
}
