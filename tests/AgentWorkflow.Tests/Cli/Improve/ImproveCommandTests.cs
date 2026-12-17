using System.Text.Json;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Cli;
using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Cli.Improve;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using static AgentWorkflow.Tests.Cli.Improve.ImproveFixtures;

namespace AgentWorkflow.Tests.Cli.Improve;

public sealed class ImproveCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    private static FakeTimeProvider Clock => new(Now);

    private Task<int> Run(string[] args, IImproveStore store, ImproveOptions? options = null, Dictionary<string, string?>? flags = null, CancellationToken? ct = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(flags ?? []).Build();
        var retry = new ImproveRetry(new FireRetryOptions { RetryCount = 1, BaseDelay = TimeSpan.FromMilliseconds(1) }, (_, _) => Task.CompletedTask);
        return ImproveCommand.RunAsync(args, _ => Outcome.Ok(new ImproveSession(config, options ?? Options(), store, retry)), Clock, _out, _err, ct ?? Ct);
    }

    private static FakeImproveStore Tasks() => new(
        [
            new FakeItem("T1", "task", "dev") { History = [Row("dev", "2026-01-09T00:00:00Z"), Row("review", "2026-01-09T02:00:00Z"), Row("dev", "2026-01-09T05:00:00Z")] },
            new FakeItem("T2", "task", "x") { Blocking = ["skip-me"] },
        ],
        new SendBacks(new Dictionary<string, int> { ["T1"] = 1 }));

    [Theory]
    [InlineData(new[] { "improve", "detect" }, true)]
    [InlineData(new[] { "improve" }, true)]
    [InlineData(new[] { "dashboard" }, false)]
    public void Matches_only_the_improve_verb(string[] args, bool expected) => ImproveCommand.Matches(args).ShouldBe(expected);

    [Fact]
    public void Options_drop_the_verb_and_the_subcommand() =>
        ImproveCommand.Options(["improve", "verify", "--item", "I1"]).ShouldBe(["--item", "I1"]);

    [Theory]
    [InlineData(new[] { "improve", "--help" }, true)]
    [InlineData(new[] { "improve", "detect", "-h" }, true)]
    [InlineData(new[] { "improve" }, false)]
    [InlineData(new[] { "improve", "detect" }, false)]
    public void Help_is_shown_only_for_a_help_flag(string[] args, bool expected) => ImproveCommand.IsHelp(args).ShouldBe(expected);

    [Fact]
    public void The_usage_names_the_subcommands_flags_and_exit_codes()
    {
        foreach (var word in new[] { "detect", "intake", "verify", "--item", "--format", "--env-file", "exit", "Improve:Role" }) ImproveCommand.Usage.ShouldContain(word);
    }

    [Fact]
    public async Task Detect_with_json_prints_a_parsable_report_and_writes_nothing()
    {
        var store = Tasks();

        var code = await Run(["improve", "detect"], store, flags: new() { ["format"] = "json" });

        code.ShouldBe((int)ImproveExit.Findings);
        using var parsed = JsonDocument.Parse(_out.ToString());
        parsed.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).ShouldBe(["T1"]);
        parsed.RootElement.GetProperty("items")[0].GetProperty("bounces").GetInt32().ShouldBe(1);
        parsed.RootElement.GetProperty("items")[0].GetProperty("loops").GetProperty("dev").GetInt32().ShouldBe(2);
        parsed.RootElement.GetProperty("skipped")[0].GetProperty("code").GetString().ShouldBe("skip-me");
        store.Writes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(3, 3, 3, ImproveExit.Ok)]
    [InlineData(1, 3, 3, ImproveExit.Findings)]
    [InlineData(3, 2, 3, ImproveExit.Findings)]
    [InlineData(3, 3, 1, ImproveExit.Ok)]
    public async Task Detect_exits_1_only_when_a_threshold_is_reached(int sendBacks, int entries, int escalations, ImproveExit expected)
    {
        var options = Options();
        options.Thresholds = new ThresholdOptions { SendBacksPerItem = sendBacks, StateEntriesPerItem = entries, EscalationsPerItem = escalations };

        var code = await Run(["improve", "detect"], Tasks(), options);

        code.ShouldBe((int)expected);
    }

    [Fact]
    public async Task Intake_prints_the_filed_ids_and_exits_0()
    {
        var store = new FakeImproveStore([Anchor("file-improvement"), Flag("F1", Signature, "resolve"), Flag("F2", Signature, "resolve"), Flag("F3", Signature, "resolve")]);

        var code = await Run(["improve", "intake"], store);

        code.ShouldBe((int)ImproveExit.Ok);
        _out.ToString().ShouldContain("NEW-1");
        store.Filed.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_write_that_keeps_losing_the_race_exits_3_naming_the_code()
    {
        var store = new FakeImproveStore([Anchor("file-improvement"), Flag("F1", Signature, "resolve"), Flag("F2", Signature, "resolve")]);
        for (var i = 0; i < 5; i++) store.FileFailures.Enqueue(new Violation(PlanCodes.PlanContended, "busy", "ANCHOR"));

        var code = await Run(["improve", "intake"], store);

        code.ShouldBe((int)ImproveExit.StoreFailure);
        _err.ToString().ShouldContain(PlanCodes.PlanContended);
    }

    [Theory]
    [InlineData(1, "2026-01-05T00:00:00Z", ImproveExit.Ok)]
    [InlineData(2, "2026-01-05T00:00:00Z", ImproveExit.Findings)]
    [InlineData(0, "2026-01-09T20:00:00Z", ImproveExit.NotReady)]
    public async Task Verify_maps_the_outcome_to_an_exit_code(int flagCount, string appliedAt, ImproveExit expected)
    {
        var options = Options();
        options.Verify.Window = new WindowOptions { Days = 1 };
        options.Verify.CompletedTypes = [];
        options.Verify.CompletedStates = [];
        var improvement = new FakeItem("I1", "improvement", "applied", "ANCHOR")
        {
            Parts = new Dictionary<string, string> { ["baseline"] = """{"metric":"flag-recurrence","signature":"a|b|c","count":3,"at":"2026-01-01T00:00:00.000Z"}""" },
            History = [Row("applied", appliedAt)],
        };
        var store = new FakeImproveStore([improvement, .. Enumerable.Range(1, flagCount).Select(n => Flag($"F{n}", Signature))]);

        var code = await Run(["improve", "verify"], store, options, new() { ["item"] = "I1" });

        code.ShouldBe((int)expected);
    }

    [Fact]
    public async Task Verify_without_an_item_exits_2_naming_the_option()
    {
        var code = await Run(["improve", "verify"], new FakeImproveStore([]));

        code.ShouldBe((int)ImproveExit.Usage);
        _err.ToString().ShouldContain("--item");
    }

    [Fact]
    public async Task An_unknown_subcommand_exits_2_with_the_usage()
    {
        var code = await Run(["improve", "mend"], new FakeImproveStore([]));

        code.ShouldBe((int)ImproveExit.Usage);
        _err.ToString().ShouldContain("mend");
        _err.ToString().ShouldContain("usage:");
    }

    [Fact]
    public async Task A_bare_verb_prints_the_usage_and_exits_2()
    {
        var code = await Run(["improve"], new FakeImproveStore([]));

        code.ShouldBe((int)ImproveExit.Usage);
        _err.ToString().ShouldContain("usage:");
        _err.ToString().ShouldNotContain("unknown command");
    }

    [Fact]
    public async Task A_failure_while_building_the_host_is_a_configuration_error_and_exits_2()
    {
        var code = await ImproveCommand.RunAsync(["improve", "detect"], _ => throw new InvalidOperationException("Workflows must name one workflow."), Clock, _out, _err, Ct);

        code.ShouldBe((int)ImproveExit.Usage);
        _err.ToString().ShouldContain("Workflows must name one workflow.");
    }

    [Fact]
    public async Task An_unexpected_failure_while_running_exits_3()
    {
        var store = Substitute.For<IImproveStore>();
        store.QueryAsync(Arg.Any<ItemQuery>(), Arg.Any<CancellationToken>()).Returns<Task<Outcome<IReadOnlyList<ItemRef>>>>(_ => throw new IOException("disk gone"));

        var code = await Run(["improve", "detect"], store);

        code.ShouldBe((int)ImproveExit.StoreFailure);
        _err.ToString().ShouldContain("disk gone");
    }

    [Fact]
    public async Task A_cancelled_run_exits_130()
    {
        var store = Substitute.For<IImproveStore>();
        store.QueryAsync(Arg.Any<ItemQuery>(), Arg.Any<CancellationToken>()).Returns<Task<Outcome<IReadOnlyList<ItemRef>>>>(_ => throw new OperationCanceledException());
        using var interrupt = new CancellationTokenSource();
        await interrupt.CancelAsync();

        var code = await Run(["improve", "detect"], store, ct: interrupt.Token);

        code.ShouldBe((int)ImproveExit.Interrupted);
    }

    [Fact]
    public async Task A_timeout_inside_the_store_is_a_failure_not_an_interruption()
    {
        var store = Substitute.For<IImproveStore>();
        store.QueryAsync(Arg.Any<ItemQuery>(), Arg.Any<CancellationToken>()).Returns<Task<Outcome<IReadOnlyList<ItemRef>>>>(_ => throw new TaskCanceledException("request timed out"));

        var code = await Run(["improve", "detect"], store);

        code.ShouldBe((int)ImproveExit.StoreFailure);
        _err.ToString().ShouldContain("request timed out");
    }

    [Fact]
    public async Task A_cancelled_run_while_opening_exits_130()
    {
        using var interrupt = new CancellationTokenSource();
        await interrupt.CancelAsync();

        var code = await ImproveCommand.RunAsync(["improve", "detect"], _ => throw new OperationCanceledException(), Clock, _out, _err, interrupt.Token);

        code.ShouldBe((int)ImproveExit.Interrupted);
    }

    [Fact]
    public async Task A_timeout_while_opening_is_a_configuration_error_exit_2()
    {
        var code = await ImproveCommand.RunAsync(["improve", "detect"], _ => throw new TaskCanceledException("timed out"), Clock, _out, _err, Ct);

        code.ShouldBe((int)ImproveExit.Usage);
    }

    [Fact]
    public async Task An_unknown_format_exits_2()
    {
        var code = await Run(["improve", "detect"], Tasks(), flags: new() { ["format"] = "xml" });

        code.ShouldBe((int)ImproveExit.Usage);
        _err.ToString().ShouldContain("xml");
    }

    [Fact]
    public async Task A_setting_left_out_exits_2_naming_the_key_and_reads_nothing()
    {
        var store = Tasks();

        var code = await Run(["improve", "detect"], store, new ImproveOptions { Role = "improver", Actor = "improve-1" });

        code.ShouldBe((int)ImproveExit.Usage);
        _err.ToString().ShouldContain("Improve:Detect:Types");
        store.QueriedTypes.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_store_refusal_exits_3_with_its_code()
    {
        var store = new FakeImproveStore([]);
        var options = Options();
        options.Verify.Window = new WindowOptions { Days = 1 };

        var code = await Run(["improve", "verify"], store, options, new() { ["item"] = "MISSING" });

        code.ShouldBe((int)ImproveExit.StoreFailure);
        _err.ToString().ShouldContain(ViolationCode.NotFound);
    }

    [Fact]
    public async Task A_failure_to_open_the_session_is_reported_by_its_violation()
    {
        var code = await ImproveCommand.RunAsync(
            ["improve", "detect"], _ => Outcome.Fail<ImproveSession>(ImproveOptions.Invalid("Role", "Role 'x' is not a role of the workflow.")), Clock, _out, _err, Ct);

        code.ShouldBe((int)ImproveExit.Usage);
        _err.ToString().ShouldContain("not a role");
    }
}
