using AgentWorkflow.Core.Contracts;
using System.Diagnostics.Metrics;
using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Cli.Agents.Cli;
using AgentWorkflow.Cli.Agents.Run;
using AgentWorkflow.Application.Telemetry;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Agents.Run;

// Run tokens and turns, comparable with Claude's own usage. PROJ-198: launches carry the core tags.
public sealed class LaunchTelemetryRunLogTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 10, 20, 9, 0, 0, TimeSpan.Zero);
    private readonly List<(string Name, long Value, Dictionary<string, string?> Tags)> _seen = [];
    private readonly MeterListener _listener = new();
    private readonly string _item = "ITEM-" + Guid.NewGuid().ToString("N");

    public LaunchTelemetryRunLogTests()
    {
        _listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == OtelTransitionLog.MeterName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var map = tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString());
            lock (_seen)
            {
                _seen.Add((instrument.Name, value, map));
            }
        });
        _listener.Start();
    }

    public void Dispose() => _listener.Dispose();

    private static LaunchTelemetryRunLog Log(IRunLog inner, string workflow) =>
        new(inner, new OtelCallLog(Microsoft.Extensions.Logging.Abstractions.NullLogger<OtelCallLog>.Instance), workflow);

    private static IRunLog Inner(Violation? result = null)
    {
        var inner = Substitute.For<IRunLog>();
        inner.AppendAsync(Arg.Any<RunRecord>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(result));
        return inner;
    }

    private RunRecord Record(AgentExit exit, string? item = null) =>
        new(item ?? _item, "dev", "claude", "dev-run1", 1, Start, Start.AddMinutes(3), Attempt.NoChange, exit, "story", "doing");

    private List<(string Name, long Value, Dictionary<string, string?> Tags)> Mine(string? item = null)
    {
        lock (_seen)
        {
            return _seen.Where(m => m.Name.StartsWith("aw.run.", StringComparison.Ordinal) && m.Tags.GetValueOrDefault("item") == (item ?? _item)).ToList();
        }
    }

    private static string Usage(long input, long output, long creation, long read) =>
        $$$"""{"type":"result","num_turns":3,"usage":{"input_tokens":{{{input}}},"output_tokens":{{{output}}},"cache_creation_input_tokens":{{{creation}}},"cache_read_input_tokens":{{{read}}}}}""";

    [Fact]
    public async Task A_completed_run_records_tokens_and_turns_by_workflow_role_item_and_outcome()
    {
        var log = Log(Inner(), "wf-a");

        await log.AppendAsync(Record(new AgentExit(ExitKind.Completed, Tokens: 1300, Turns: 4)), CancellationToken.None);

        var seen = Mine();
        seen.Select(m => (m.Name, m.Value)).Order().ShouldBe([("aw.run.tokens", 1300L), ("aw.run.turns", 4L)]);
        foreach (var m in seen)
        {
            m.Tags.ShouldBe(
                new Dictionary<string, string?>
                {
                    ["workflow"] = "wf-a",
                    ["item"] = _item,
                    ["type"] = "story",
                    ["state"] = "doing",
                    ["role"] = "dev",
                    ["actor"] = "dev-run1",
                    ["tool"] = "launch",
                    ["outcome"] = "completed",
                    ["host"] = "run",
                },
                ignoreOrder: true);
        }
    }

    [Theory]
    [InlineData(ExitKind.Completed, "completed")]
    [InlineData(ExitKind.Failed, "failed")]
    [InlineData(ExitKind.CapReached, "cap-reached")]
    [InlineData(ExitKind.Stopped, "stopped")]
    public async Task Each_exit_kind_maps_to_its_outcome_name(ExitKind kind, string expected)
    {
        var log = Log(Inner(), "wf");

        await log.AppendAsync(Record(new AgentExit(kind, Tokens: 10, Turns: 1)), CancellationToken.None);

        Mine().Select(m => m.Tags["outcome"]).Distinct().ShouldBe([expected]);
    }

    [Fact]
    public async Task Tokens_are_input_plus_output_plus_cache_creation_and_leave_cache_reads_out()
    {
        var tracker = new StreamJsonTracker();
        tracker.Feed(Usage(input: 100, output: 200, creation: 300, read: 1000));
        var log = Log(Inner(), "wf");

        await log.AppendAsync(Record(new AgentExit(ExitKind.Completed, Tokens: tracker.Tokens, Turns: tracker.Turns)), CancellationToken.None);

        Mine().Single(m => m.Name == "aw.run.tokens").Value.ShouldBe(600);
    }

    [Fact]
    public void The_run_side_and_the_Claude_side_of_the_drift_comparison_share_one_token_formula()
    {
        // Claude's side is claude_code_token_usage_tokens_total over these types; the run side is the tracker's total.
        RunTokenBasis.ClaudeTypes.ShouldBe(["input", "output", "cacheCreation"]);
        RunTokenBasis.UsageFields.ShouldBe(["input_tokens", "output_tokens", "cache_creation_input_tokens"]);

        // The tracker must total exactly the basis: each field alone counts, a cache read never does.
        foreach (var field in RunTokenBasis.UsageFields)
        {
            var tracker = new StreamJsonTracker();
            tracker.Feed($$$"""{"type":"result","usage":{"{{{field}}}":7,"cache_read_input_tokens":999}}""");
            tracker.Tokens.ShouldBe(7, field);
        }

        var excluded = new StreamJsonTracker();
        excluded.Feed("""{"type":"result","usage":{"cache_read_input_tokens":999}}""");
        excluded.Tokens.ShouldBeNull();
    }

    [Fact]
    public async Task A_run_with_no_usage_records_zero_for_both_counters()
    {
        var log = Log(Inner(), "wf");

        await log.AppendAsync(Record(new AgentExit(ExitKind.Failed)), CancellationToken.None);

        Mine().Select(m => (m.Name, m.Value)).Order().ShouldBe([("aw.run.tokens", 0L), ("aw.run.turns", 0L)]);
    }

    [Fact]
    public async Task An_inner_failure_propagates_and_records_nothing_while_a_returned_violation_is_passed_on_and_recorded()
    {
        var throwing = Substitute.For<IRunLog>();
        throwing.AppendAsync(Arg.Any<RunRecord>(), Arg.Any<CancellationToken>()).ThrowsAsync(new IOException("disk"));
        await Should.ThrowAsync<IOException>(() => Log(throwing, "wf").AppendAsync(Record(new AgentExit(ExitKind.Completed, Tokens: 5, Turns: 1)), CancellationToken.None));
        Mine().ShouldBeEmpty();

        var violation = new Violation(ViolationCode.StoreUnavailable, "locked", "p");
        var result = await Log(Inner(violation), "wf").AppendAsync(Record(new AgentExit(ExitKind.Completed, Tokens: 5, Turns: 1)), CancellationToken.None);

        result.ShouldBe(violation);
        Mine().Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_run_without_an_item_uses_the_none_placeholder()
    {
        var log = Log(Inner(), "wf");

        await log.AppendAsync(Record(new AgentExit(ExitKind.Completed, Tokens: 5, Turns: 1), item: ""), CancellationToken.None);

        Mine(TelemetryNames.None).Count.ShouldBeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task Two_runs_of_one_item_add_up()
    {
        var log = Log(Inner(), "wf");

        await log.AppendAsync(Record(new AgentExit(ExitKind.Failed, Tokens: 100, Turns: 2)), CancellationToken.None);
        await log.AppendAsync(Record(new AgentExit(ExitKind.Completed, Tokens: 250, Turns: 3)), CancellationToken.None);

        Mine().Where(m => m.Name == "aw.run.tokens").Sum(m => m.Value).ShouldBe(350);
        Mine().Where(m => m.Name == "aw.run.turns").Sum(m => m.Value).ShouldBe(5);
    }

    [Fact]
    public async Task Reading_attempts_is_delegated_unchanged()
    {
        var inner = Inner();
        IReadOnlyDictionary<string, int> counters = new Dictionary<string, int> { ["A"] = 2 };
        var ok = new Outcome<IReadOnlyDictionary<string, int>>.Ok(counters);
        inner.ReadAttemptsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<Outcome<IReadOnlyDictionary<string, int>>>(ok));

        (await Log(inner, "wf").ReadAttemptsAsync(CancellationToken.None)).ShouldBe(ok);
    }
}
