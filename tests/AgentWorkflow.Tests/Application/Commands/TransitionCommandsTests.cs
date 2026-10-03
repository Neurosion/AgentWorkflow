using AgentWorkflow.Application.Commands;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Application.Commands;

public class TransitionCommandsTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly ICommandCatalog _catalog = Substitute.For<ICommandCatalog>();
    private readonly ICommandRunner _runner = Substitute.For<ICommandRunner>();
    private readonly WorkItem _item = new(new("AW-US-1-T1"), new("task"), "Build it", new("in-review"));
    private readonly Actor _actor = new(new("dev-1"), new("dev"));

    private const string RefPattern = "(?!-)[A-Za-z0-9/_.-]+";

    private static CommandSpec Merge(string? records = "merge") => new(
        "merge", "git", [new(["merge", "--no-ff", "{ref}"], null)], new Dictionary<string, InputSpec> { ["ref"] = new(RefPattern, true, null) },
        null, TimeSpan.FromSeconds(5), 1000, records, []);

    private Task<Outcome<IReadOnlyList<CommandRecord>>> Go(string template, string repo = "/repo", string output = "{}") =>
        new TransitionCommands(_catalog, _runner, new(repo, "task/{id}", "wt/{id}"))
            .RunAsync([new("merge", [new("ref", template)])], _item, StageOutput.Parse(output), _actor, Ct);

    private static IReadOnlyList<Violation> Violations(Outcome<IReadOnlyList<CommandRecord>> outcome) =>
        outcome.ShouldBeOfType<Outcome<IReadOnlyList<CommandRecord>>.Failed>().Violations;

    [Fact]
    public async Task Runs_the_command_with_expanded_arguments_and_reports_its_record()
    {
        _catalog.Find("merge").Returns(Merge());
        _runner.RunAsync(Arg.Any<CommandInvocation>(), Arg.Any<CancellationToken>()).Returns(new CommandResult(0, "abc123\n", false));

        var record = (await Go("{branch}")).ShouldBeOfType<Outcome<IReadOnlyList<CommandRecord>>.Ok>().Value.ShouldHaveSingleItem();

        record.Kind.ShouldBe(new ActivityKind("merge"));
        record.Output.ShouldBe("abc123\n");
        await _runner.Received(1).RunAsync(
            Arg.Is<CommandInvocation>(i => i.Executable == "git" && i.Args.SequenceEqual(new[] { "merge", "--no-ff", "task/AW-US-1-T1" })), Ct);
    }

    [Fact]
    public async Task A_command_whose_skip_path_exists_is_not_run()
    {
        _catalog.Find("merge").Returns(Merge() with { SkipWhenExists = "{worktree}/.git" });
        _runner.Exists(Arg.Is<string>(p => p.Replace('\\', '/').EndsWith("AW-US-1-T1/.git", StringComparison.Ordinal))).Returns(true);

        (await Go("{branch}")).ShouldBeOfType<Outcome<IReadOnlyList<CommandRecord>>.Ok>().Value.ShouldBeEmpty();

        await _runner.DidNotReceive().RunAsync(Arg.Any<CommandInvocation>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_command_whose_skip_path_is_absent_runs()
    {
        _catalog.Find("merge").Returns(Merge() with { SkipWhenExists = "{worktree}/.git" });
        _runner.RunAsync(Arg.Any<CommandInvocation>(), Arg.Any<CancellationToken>()).Returns(new CommandResult(0, "ok", false));

        (await Go("{branch}")).ShouldBeOfType<Outcome<IReadOnlyList<CommandRecord>>.Ok>().Value.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Nonzero_exit_fails_with_the_output()
    {
        _catalog.Find("merge").Returns(Merge());
        _runner.RunAsync(Arg.Any<CommandInvocation>(), Arg.Any<CancellationToken>()).Returns(new CommandResult(1, "CONFLICT", false));

        var failed = Violations(await Go("{branch}")).ShouldHaveSingleItem();

        failed.Code.ShouldBe(ViolationCode.CommandFailed);
        failed.Message.ShouldContain("CONFLICT");
    }

    [Fact]
    public async Task Timeout_fails()
    {
        _catalog.Find("merge").Returns(Merge());
        _runner.RunAsync(Arg.Any<CommandInvocation>(), Arg.Any<CancellationToken>()).Returns(new CommandResult(-1, "", true));

        Violations(await Go("{branch}")).Single().Message.ShouldContain("timed out");
    }

    [Theory]
    [InlineData("--upload-pack=evil")]
    [InlineData("a b")]
    [InlineData("x;y")]
    [InlineData("$(id)")]
    public async Task A_value_outside_the_parameter_pattern_is_rejected_without_running(string injected)
    {
        _catalog.Find("merge").Returns(Merge());

        var result = await Go("{output.ref}", output: System.Text.Json.JsonSerializer.Serialize(new { @ref = injected }));

        Violations(result).Single().Message.ShouldContain("rejected");
        await _runner.DidNotReceive().RunAsync(Arg.Any<CommandInvocation>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_command_missing_from_the_catalog_is_rejected()
    {
        Violations(await Go("{branch}")).Single().Message.ShouldContain("not configured");
    }

    [Fact]
    public async Task A_variable_with_no_value_fails_without_running()
    {
        _catalog.Find("merge").Returns(Merge());

        Violations(await Go("{worktree}", repo: "")).Single().Message.ShouldContain("no value");
        await _runner.DidNotReceive().RunAsync(Arg.Any<CommandInvocation>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_substituted_value_is_not_expanded_again()
    {
        _catalog.Find("merge").Returns(Merge() with { Inputs = new Dictionary<string, InputSpec> { ["ref"] = new(".+", true, null) } });
        _runner.RunAsync(Arg.Any<CommandInvocation>(), Arg.Any<CancellationToken>()).Returns(new CommandResult(0, "", false));

        await Go("{output.ref}", output: """{"ref": "{actor}"}""");

        await _runner.Received(1).RunAsync(Arg.Is<CommandInvocation>(i => i.Args[2] == "{actor}"), Ct);
    }

    // Optional message: `-m <message>` when set, `--no-edit` when not.
    private static CommandSpec Optional(string? @default = null) => new(
        "merge", "git",
        [
            new(["merge"], null),
            new(["-m", "{message}"], new("message", null, false)),
            new(["--no-edit"], new("message", null, true)),
            new(["--"], new("mode", "strict", false)),
            new(["{ref}"], null),
        ],
        new Dictionary<string, InputSpec>
        {
            ["ref"] = new(RefPattern, true, null),
            ["message"] = new("[A-Za-z ]+", false, @default),
            ["mode"] = new("strict|loose", false, "loose"),
        },
        null, TimeSpan.FromSeconds(5), 1000, null, []);

    private async Task<string[]> Ran(CommandSpec spec, params (string Name, string Template)[] with)
    {
        _catalog.Find("merge").Returns(spec);
        _runner.RunAsync(Arg.Any<CommandInvocation>(), Arg.Any<CancellationToken>()).Returns(new CommandResult(0, "", false));

        (await new TransitionCommands(_catalog, _runner, new("/repo", "task/{id}", "wt/{id}"))
            .RunAsync([new RunRef("merge", [.. with.Select(w => new RunArg(w.Name, w.Template))])], _item, StageOutput.Parse("{}"), _actor, Ct)).ShouldBeOfType<Outcome<IReadOnlyList<CommandRecord>>.Ok>();
        return [.. _runner.ReceivedCalls().Select(c => (CommandInvocation)c.GetArguments()[0]!).Single().Args];
    }

    [Fact]
    public async Task An_unset_optional_input_drops_its_guarded_arguments() =>
        (await Ran(Optional(), ("ref", "main"))).ShouldBe(["merge", "--no-edit", "main"]);

    [Fact]
    public async Task A_set_optional_input_includes_its_guarded_arguments() =>
        (await Ran(Optional(), ("ref", "main"), ("message", "hello"))).ShouldBe(["merge", "-m", "hello", "main"]);

    [Fact]
    public async Task A_default_fills_an_input_the_workflow_omits() =>
        (await Ran(Optional("fallback"), ("ref", "main"))).ShouldBe(["merge", "-m", "fallback", "main"]);

    [Fact]
    public async Task An_equals_condition_matches_the_input_value() =>
        (await Ran(Optional(), ("ref", "main"), ("mode", "strict"))).ShouldBe(["merge", "--no-edit", "--", "main"]);

    [Fact]
    public async Task An_optional_input_whose_variable_has_no_value_counts_as_unset() =>
        (await Ran(Optional(), ("ref", "main"), ("message", "{output.note}"))).ShouldBe(["merge", "--no-edit", "main"]);

    [Fact]
    public async Task A_supplied_optional_value_still_has_to_match_its_pattern()
    {
        _catalog.Find("merge").Returns(Optional());

        var result = await new TransitionCommands(_catalog, _runner, new("/repo", "task/{id}", "wt/{id}"))
            .RunAsync([new RunRef("merge", [new("ref", "main"), new("message", "no;way")])], _item, StageOutput.Parse("{}"), _actor, Ct);

        Violations(result).Single().Message.ShouldContain("rejected");
    }

    [Fact]
    public async Task A_missing_required_input_is_reported()
    {
        _catalog.Find("merge").Returns(Merge());

        var result = await new TransitionCommands(_catalog, _runner, new("/repo", "task/{id}", "wt/{id}"))
            .RunAsync([new("merge", [])], _item, StageOutput.Parse("{}"), _actor, Ct);

        Violations(result).Single().Message.ShouldContain("needs input 'ref'");
    }
}
