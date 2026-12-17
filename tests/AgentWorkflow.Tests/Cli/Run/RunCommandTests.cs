using Microsoft.Extensions.Configuration;
using AgentWorkflow.Cli.Orchestration.Scheduler;
using AgentWorkflow.Cli;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Run;

// `run` over the real host composition: file store, real workflow file, pwsh stub agents.
public sealed class RunCommandTests : IDisposable
{
    private readonly RunFixture _fx = new();

    public void Dispose() => _fx.Dispose();

    [Theory]
    [InlineData(new[] { "run" }, true)]
    [InlineData(new[] { "run", "--dry-run" }, true)]
    [InlineData(new[] { "dashboard" }, false)]
    [InlineData(new string[] { }, false)]
    public void Matches_only_the_run_verb(string[] args, bool expected) => RunCommand.Matches(args).ShouldBe(expected);

    [Fact]
    public void Prompt_var_flags_map_to_prompt_variable_config_keys()
    {
        RunCommand.Options(["run", "--prompt-var-goal=ship it", "--prompt-var-Who", "me", "--workflow", "w"])
            .ShouldBe(["--Run:Prompt:Variables:goal", "ship it", "--Run:Prompt:Variables:Who", "me", "--workflow", "w"]);
    }

    [Fact]
    public void Cli_prompt_var_beats_config()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Run:Prompt:Variables:goal"] = "from config", ["Run:Prompt:Variables:keep"] = "k" })
            .AddCommandLine(RunCommand.Options(["run", "--prompt-var-goal=from cli"]))
            .Build();

        var vars = config.GetSection("Run").Get<AgentWorkflow.Cli.Orchestration.Options.RunOptions>()!.Prompt.Variables;

        vars["goal"].ShouldBe("from cli");
        vars["keep"].ShouldBe("k");
    }

    [Fact]
    public void Options_drops_the_verb_and_gives_a_bare_dry_run_a_value()
    {
        RunCommand.Options(["run", "--dry-run"]).ShouldBe(["--dry-run", "true"]);
        RunCommand.Options(["run", "--dry-run", "--workflow", "w"]).ShouldBe(["--dry-run", "true", "--workflow", "w"]);
        RunCommand.Options(["run", "--workflow", "w"]).ShouldBe(["--workflow", "w"]);
    }

    [Fact]
    public void Options_maps_filter_and_cap_flags_to_config_keys_with_repeats_indexed()
    {
        RunCommand.Options(["run", "--item", "A-1", "--type", "story", "--item", "A-2", "--type=bug", "--priority-at-most", "3", "--max-launches=4", "--max-tokens", "1000", "--dry-run"])
            .ShouldBe([
                "--Run:Filter:Items:0", "A-1", "--Run:Filter:Types:0", "story", "--Run:Filter:Items:1", "A-2", "--Run:Filter:Types:1", "bug",
                "--Run:Filter:PriorityAtMost", "3", "--Run:MaxLaunches", "4", "--Run:MaxTotalTokens", "1000", "--dry-run", "true"]);
    }

    [Fact]
    public async Task Dry_run_applies_the_same_item_filter_as_a_run()
    {
        using var fx = new RunFixture(RunFixture.TwoRoleWorkflow);
        fx.Item("AW-ST-1");
        fx.Item("AW-ST-2");
        var (command, args, _) = fx.Stub("a");
        var stdout = new StringWriter();

        var exit = await RunCommand.RunAsync(
            () => fx.Host(new StringWriter(), fx.Args(Agents(command, args), Roles(), [.. RunCommand.Options(["run", "--item", "AW-ST-2", "--dry-run"])])),
            stdout, new StringWriter(), TestContext.Current.CancellationToken);

        exit.ShouldBe(0);
        stdout.ToString().ShouldContain("would start AW-ST-2 as dev");
        stdout.ToString().ShouldNotContain("AW-ST-1");
        stdout.ToString().ShouldContain("1 item(s) ready");
    }

    [Fact]
    public async Task Dry_run_with_type_filter_over_the_file_store_starts_only_that_type()
    {
        using var fx = new RunFixture(RunFixture.StoryAndBugWorkflow);
        fx.Item("AW-ST-1");
        fx.Item("AW-BG-1", type: "bug");

        var stdout = await DryRun(fx, "--type", "bug");

        stdout.ShouldContain("would start AW-BG-1 as dev");
        stdout.ShouldNotContain("AW-ST-1");
        stdout.ShouldContain("1 item(s) ready");
    }

    [Fact]
    public async Task Dry_run_with_several_type_flags_admits_each_named_type()
    {
        using var fx = new RunFixture(RunFixture.StoryAndBugWorkflow);
        fx.Item("AW-ST-1");
        fx.Item("AW-BG-1", type: "bug");

        (await DryRun(fx, "--type", "bug", "--type", "story")).ShouldContain("2 item(s) ready");
    }

    // Unset priority is never within a limit (ScanCandidate); priority 3 is, 5 is not.
    [Fact]
    public async Task Dry_run_with_priority_at_most_over_the_file_store_skips_lower_urgency_and_unset_priority()
    {
        using var fx = new RunFixture(RunFixture.StoryAndBugWorkflow);
        fx.Item("AW-ST-1", priority: 3);
        fx.Item("AW-ST-2", priority: 5);
        fx.Item("AW-ST-3");

        var stdout = await DryRun(fx, "--priority-at-most", "3");

        stdout.ShouldContain("would start AW-ST-1 as dev");
        stdout.ShouldNotContain("AW-ST-2");
        stdout.ShouldNotContain("AW-ST-3");
        stdout.ShouldContain("1 item(s) ready");
    }

    [Fact]
    public async Task Dry_run_notes_when_MaxLaunches_would_stop_the_run_early()
    {
        using var fx = new RunFixture(RunFixture.TwoRoleWorkflow);
        fx.Item("AW-ST-1");
        fx.Item("AW-ST-2");
        fx.Item("AW-ST-3");

        var capped = await DryRun(fx, "--max-launches", "2");
        var roomy = await DryRun(fx, "--max-launches", "3");

        capped.ShouldContain("3 item(s) ready");
        capped.ShouldContain("MaxLaunches 2 would stop the run after 2 launch(es).");
        roomy.ShouldNotContain("MaxLaunches");
    }

    private static async Task<string> DryRun(RunFixture fx, params string[] flags)
    {
        var (command, args, _) = fx.Stub("a");
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await RunCommand.RunAsync(
            () => fx.Host(new StringWriter(), fx.Args(Agents(command, args), Roles(), [.. RunCommand.Options(["run", .. flags, "--dry-run"])])),
            stdout, stderr, TestContext.Current.CancellationToken);

        exit.ShouldBe(0, stderr.ToString());
        return stdout.ToString();
    }

    [Fact]
    public void Summary_names_the_cap_that_stopped_the_run()
    {
        Printed(new RunSummary(2, false, NoEscalations, [], [], "MaxLaunches")).ShouldContain("stopped by MaxLaunches");
    }

    [Fact]
    public void Usage_documents_flags_and_the_token_cap_semantics()
    {
        RunCommand.Usage.ShouldContain("--dry-run");
        RunCommand.Usage.ShouldContain("ResumeCounters");
        RunCommand.Usage.ShouldContain("cache-creation");
        RunCommand.Usage.ShouldContain("MaxTurns is only enforced for cli");
        RunCommand.Usage.ShouldContain("Retry:Max");
    }

    // Nothing ready, or everything blocked: no launch, one line per blocked candidate with its reason, exit 0.
    [Fact]
    public async Task Nothing_ready_launches_nothing_and_exits_0()
    {
        var (command, args, marker) = _fx.Stub("a");
        var stdout = new StringWriter();

        var exit = await RunCommand.RunAsync(
            () => _fx.Host(new StringWriter(), _fx.Args(Agents(command, args), Roles())), stdout, new StringWriter(), TestContext.Current.CancellationToken);

        exit.ShouldBe(0);
        stdout.ToString().ShouldContain("nothing ready to start");
        stdout.ToString().ShouldContain("0 agent(s) launched");
        File.Exists(marker).ShouldBeFalse();
    }

    [Fact]
    public async Task A_candidate_held_by_another_actor_is_reported_with_its_reason_and_not_launched()
    {
        using var fx = new RunFixture(RunFixture.TwoRoleWorkflow);
        fx.Item("AW-ST-1", leaseOwner: "someone-else");
        var (command, args, marker) = fx.Stub("a");
        var stdout = new StringWriter();

        var exit = await RunCommand.RunAsync(
            () => fx.Host(new StringWriter(), fx.Args(Agents(command, args), Roles())), stdout, new StringWriter(), TestContext.Current.CancellationToken);

        exit.ShouldBe(0);
        var skipped = stdout.ToString().Split('\n', StringSplitOptions.TrimEntries).Where(l => l.StartsWith("skipped", StringComparison.Ordinal)).ToList();
        skipped.Count.ShouldBe(1);
        skipped[0].ShouldContain("AW-ST-1 (dev)");
        skipped[0].ShouldContain("lease-held");
        File.Exists(marker).ShouldBeFalse();
    }

    // Dry run lists what would start and touches nothing: no claim, no credential, no log, no stop file.
    [Fact]
    public async Task Dry_run_lists_ready_items_and_writes_nothing()
    {
        using var fx = new RunFixture(RunFixture.TwoRoleWorkflow);
        fx.Item("AW-ST-1");
        fx.Item("AW-ST-2", leaseOwner: "someone-else");
        var before = (One: File.ReadAllText(fx.NotePath("AW-ST-1")), Two: File.ReadAllText(fx.NotePath("AW-ST-2")));
        var (command, args, marker) = fx.Stub("a");
        var stdout = new StringWriter();
        // The signing key does not exist: a dry run must not need it.
        var noKey = fx.Args(Agents(command, args), Roles(), "--Session:PrivateKeyPath", Path.Combine(fx.Root, "missing.private.pem"), "--dry-run", "true");

        var first = await RunCommand.RunAsync(() => fx.Host(new StringWriter(), noKey), stdout, new StringWriter(), TestContext.Current.CancellationToken);
        var second = await RunCommand.RunAsync(() => fx.Host(new StringWriter(), noKey), new StringWriter(), new StringWriter(), TestContext.Current.CancellationToken);

        first.ShouldBe(0);
        second.ShouldBe(0);
        stdout.ToString().ShouldContain("would start AW-ST-1 as dev via agent 'a'");
        stdout.ToString().ShouldNotContain("would start AW-ST-2");
        File.Exists(fx.Log).ShouldBeFalse();
        File.Exists(fx.StopFile).ShouldBeFalse();
        File.Exists(marker).ShouldBeFalse();
        File.ReadAllText(fx.NotePath("AW-ST-1")).ShouldBe(before.One);
        File.ReadAllText(fx.NotePath("AW-ST-2")).ShouldBe(before.Two);
        Directory.GetFiles(fx.Store, "*.json", SearchOption.AllDirectories).Select(Path.GetFileName).Order().ShouldBe(["AW-ST-1.json", "AW-ST-2.json"]);
    }

    // A claiming role with ready work and no agent mapped is named before anything launches; nothing starts for it.
    [Fact]
    public async Task A_ready_role_with_no_mapped_agent_is_named_and_starts_nothing()
    {
        using var fx = new RunFixture(RunFixture.TwoRoleWorkflow);
        fx.Item("AW-ST-1", "review");
        var (command, args, marker) = fx.Stub("a");
        var stdout = new StringWriter();

        var exit = await RunCommand.RunAsync(
            () => fx.Host(new StringWriter(), fx.Args(Agents(command, args), Roles())), stdout, new StringWriter(), TestContext.Current.CancellationToken);

        exit.ShouldBe(0);
        stdout.ToString().ShouldContain("role 'qa' has 1 ready item(s) but no agent mapped");
        stdout.ToString().ShouldContain("0 agent(s) launched");
        File.Exists(marker).ShouldBeFalse();
        File.Exists(fx.Log).ShouldBeFalse();
    }

    [Fact]
    public async Task Invalid_configuration_reports_every_problem_and_starts_nothing()
    {
        var (command, args, marker) = _fx.Stub("a");
        var stderr = new StringWriter();

        var exit = await RunCommand.RunAsync(
            () => _fx.Host(new StringWriter(), _fx.Args(Agents(command, args), Roles(), "--Run:MaxConcurrent", "0", "--Run:Retry:Max", "-1")),
            new StringWriter(), stderr, TestContext.Current.CancellationToken);

        exit.ShouldBe(1);
        stderr.ToString().ShouldContain("Run:MaxConcurrent");
        stderr.ToString().ShouldContain("Run:Retry:Max");
        File.Exists(marker).ShouldBeFalse();
    }

    [Fact]
    public async Task No_mapped_role_is_a_startup_failure()
    {
        var stderr = new StringWriter();

        var exit = await RunCommand.RunAsync(() => _fx.Host(new StringWriter(), _fx.Args()), new StringWriter(), stderr, TestContext.Current.CancellationToken);

        exit.ShouldBe(1);
        stderr.ToString().ShouldContain("Run:Roles");
    }

    [Fact]
    public async Task An_unknown_agent_kind_fails_before_anything_starts()
    {
        var (command, args, _) = _fx.Stub("a");
        var stderr = new StringWriter();

        var exit = await RunCommand.RunAsync(
            () => _fx.Host(new StringWriter(), _fx.Args(Agents(command, args), Roles(), "--Run:Agents:a:Kind", "telepathy")), new StringWriter(), stderr, TestContext.Current.CancellationToken);

        exit.ShouldBe(1);
        stderr.ToString().ShouldContain("telepathy");
    }

    // The wiring end to end for the cli kind: scan, claim, credential, router (prompt, work dir), adapter, stub.
    [Fact]
    public async Task A_ready_item_is_claimed_and_its_agent_started_with_the_prompt_and_without_the_credential()
    {
        _fx.Item("AW-ST-1");
        var (command, args, marker) = _fx.Stub("a");
        var stdout = new StringWriter();

        var exit = await RunCommand.RunAsync(
            () => _fx.Host(stdout, _fx.Args(Agents(command, args), Roles(), "--Run:Retry:Max", "1")), stdout, new StringWriter(), TestContext.Current.CancellationToken);

        exit.ShouldBe(0, stdout.ToString());
        var seen = File.ReadAllText(marker);
        seen.ShouldContain("work item AW-ST-1");
        // The child reports its real cwd: macOS resolves the /var temp root to /private/var.
        var cwdLine = seen.Split('\n').FirstOrDefault(l => l.StartsWith("cwd=", StringComparison.Ordinal));
        cwdLine.ShouldNotBeNull();
        var root = _fx.Root.TrimEnd(Path.DirectorySeparatorChar);
        cwdLine.TrimEnd('\r')["cwd=".Length..].ShouldBeOneOf(root, "/private" + root);
        var log = File.ReadAllText(_fx.Log);
        log.ShouldContain("AW-ST-1");
        log.ShouldNotContain("eyJ");
        stdout.ToString().ShouldNotContain("eyJ");
    }

    // The scheduler (not only the dry-run preview) applies --type and --priority-at-most to the real store's candidates.
    [Theory]
    [InlineData("--type", "bug")]
    [InlineData("--priority-at-most", "3")]
    public async Task A_real_run_launches_only_items_the_filter_admits(string flag, string value)
    {
        using var fx = new RunFixture(RunFixture.StoryAndBugWorkflow);
        fx.Item("AW-BG-1", type: "bug", priority: 2);
        fx.Item("AW-ST-1", priority: 9);
        var (command, args, _) = fx.Stub("a");
        var stdout = new StringWriter();

        var exit = await RunCommand.RunAsync(
            () => fx.Host(stdout, fx.Args(Agents(command, args), Roles(), [.. RunCommand.Options(["run", flag, value]), "--Run:Retry:Max", "1"])),
            stdout, new StringWriter(), TestContext.Current.CancellationToken);

        exit.ShouldBe(0, stdout.ToString());
        stdout.ToString().ShouldContain("1 agent(s) launched");
        var log = File.ReadAllText(fx.Log);
        log.ShouldContain("AW-BG-1");
        log.ShouldNotContain("AW-ST-1");
    }

    [Fact]
    public async Task The_stop_file_ends_the_run_before_anything_launches()
    {
        _fx.Item("AW-ST-1");
        File.WriteAllText(_fx.StopFile, "");
        var (command, args, marker) = _fx.Stub("a");
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await RunCommand.RunAsync(
            () => _fx.Host(new StringWriter(), _fx.Args(Agents(command, args), Roles())), stdout, stderr, TestContext.Current.CancellationToken);

        exit.ShouldBe(0, stderr.ToString());
        stdout.ToString().ShouldContain("run stopped: 0 agent(s) launched");
        File.Exists(marker).ShouldBeFalse();
    }

    // The report is the existing summary line, then one line per failed launch and per refused release.
    private static string Printed(RunSummary summary)
    {
        var stdout = new StringWriter();
        RunCommand.WriteSummary(summary, stdout);
        return stdout.ToString();
    }

    private static readonly string[] NoEscalations = [];

    [Fact]
    public void A_normal_run_prints_only_the_summary_line()
    {
        Printed(new RunSummary(3, false, NoEscalations, [], [])).ShouldBe("run finished: 3 agent(s) launched, 0 escalated." + Environment.NewLine);
        Printed(new RunSummary(1, true, NoEscalations, [], [])).ShouldBe("run stopped: 1 agent(s) launched, 0 escalated." + Environment.NewLine);
        Printed(new RunSummary(2, false, ["X", "Y"], [], [])).ShouldBe("run finished: 2 agent(s) launched, 2 escalated: X, Y." + Environment.NewLine);
    }

    [Fact]
    public void A_failed_launch_prints_its_item_and_reason_after_the_summary_line()
    {
        Printed(new RunSummary(0, false, NoEscalations, [new FailedLaunch("A", "boom")], [])).ShouldBe(
            "run finished: 0 agent(s) launched, 0 escalated." + Environment.NewLine + "failed: A: boom" + Environment.NewLine);
    }

    [Fact]
    public void Every_failed_launch_prints_in_order()
    {
        Printed(new RunSummary(0, false, NoEscalations, [new FailedLaunch("B", "x"), new FailedLaunch("A", "y")], [])).ShouldBe(
            "run finished: 0 agent(s) launched, 0 escalated." + Environment.NewLine + "failed: B: x" + Environment.NewLine + "failed: A: y" + Environment.NewLine);
    }

    [Fact]
    public void A_refused_release_prints_its_item_and_every_code()
    {
        Printed(new RunSummary(1, false, NoEscalations, [], [new RefusedRelease("A", ["illegal-transition", "role-denied"])])).ShouldBe(
            "run finished: 1 agent(s) launched, 0 escalated." + Environment.NewLine + "release refused: A: illegal-transition, role-denied" + Environment.NewLine);
    }

    [Fact]
    public void Every_refused_release_prints()
    {
        var refused = new[] { new RefusedRelease("A", ["a"]), new RefusedRelease("B", ["b"]), new RefusedRelease("C", ["c"]) };

        Printed(new RunSummary(3, false, NoEscalations, [], refused)).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Skip(1).ShouldBe(
            ["release refused: A: a", "release refused: B: b", "release refused: C: c"]);
    }

    // A state entered by a lease-taking move with no move that releases it is refused when the definition loads, so a run cannot start on it.
    [Fact]
    public async Task A_workflow_with_no_way_to_release_its_lease_does_not_load()
    {
        const string noRelease = """
            roles: [dev, human]
            types:
              story:
                initial: open
                states:
                  open:
                    actions:
                      claim: {roles: dev, lease: PT1H}
                      finish: {roles: dev, to: done, if: {lease-claimed-by: true}}
                  done: {}
            """;
        using var fx = new RunFixture(noRelease);
        fx.Item("AW-ST-1");
        var (command, args, _) = fx.Stub("a");
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await RunCommand.RunAsync(
            () => fx.Host(new StringWriter(), fx.Args(Agents(command, args), Roles(), "--Run:Retry:Max", "1")), stdout, stderr, TestContext.Current.CancellationToken);

        exit.ShouldBe(1);
        stderr.ToString().ShouldContain("lease-leak");
    }

    private static Dictionary<string, string> Agents(string command, string[] args) => new() { ["a"] = RunFixture.Spec(command, args) };

    private static Dictionary<string, string> Roles() => new() { ["dev"] = "a" };
}
