using System.Text.RegularExpressions;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// The dev finding fix of samples/agentworkflow.workflow.yaml on a real git repo with samples/commands.yaml: the claim opens task/<finding id> from main,
// `fixed` refuses a dirty worktree and a failing lint, build or unfiltered test run, `fixed-light` accepts only a docs-only range. Lint, build and run-tests
// are stand-ins as in SampleSubmitGateTests: each appends its name to calls.log, prints a test total, fails on a committed <name>.broken and sleeps on
// <name>.sleep.
public sealed class SampleFindingFixGateTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private sealed class TickClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "aw-findinggate-" + Guid.NewGuid().ToString("N"));

    private string Repo => Path.Combine(_root, "repo");

    private string Worktree => Path.Combine(Repo, "agents", "worktrees", "F-1");

    private string Calls => Path.Combine(_root, "calls.log");

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private static string Samples()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "samples", "features"))) return Path.Combine(d.FullName, "samples");
        throw new DirectoryNotFoundException("samples not found above the test binary");
    }

    private static string Git(string dir, params string[] args)
    {
        var (exit, output, error) = ReviewCheckoutCleanupTests.Run("git", dir, args);
        exit.ShouldBe(0, error);
        return output;
    }

    private static string Stub(string name) =>
        "      name: git\n"
        + "      args: [-C, \"{worktree}\", -c, 'alias.stub=!f() { echo \"total: 1\"; echo \"$1\" >> \"$2\"; test ! -f \"$1.sleep\" || sleep 30; "
        + "if test -f \"$1.broken\"; then cat \"$1.broken\"; exit 1; fi; }; f', stub, " + name + ", \"{repo}/../calls.log\"]";

    private static string Stubbed(string catalog)
    {
        var text = catalog.ReplaceLineEndings("\n");
        foreach (var (real, stub) in new[]
        {
            ("      name: dotnet\n      args: [format, --verify-no-changes]", Stub("lint")),
            ("      name: dotnet\n      args: [build, --nologo, -warnaserror]", Stub("build")),
            ("      name: dotnet\n      args:\n        - test\n        - {if: filter, args: [--filter, \"{filter}\", \"-p:VSTestCLIRunSettings=xUnit.DiagnosticMessages=true\", \"-p:VSTestLogger=console%3Bverbosity=normal\"]}\n"
                + "        - {unless: filter, args: [\"-p:VSTestCLIRunSettings=RunConfiguration.TreatNoTestsAsError=true\"]}", Stub("run-tests")),
        })
        {
            text.ShouldContain(real);
            text = text.Replace(real, stub, StringComparison.Ordinal);
        }

        return text;
    }

    private InMemoryStateStore _store = new();
    private PlanningEngine _engine = null!;
    private Dispatcher _dispatcher = null!;

    // Finding F-1 open: no claim yet.
    private void World(Func<string, string>? edit = null)
    {
        Directory.CreateDirectory(Repo);
        Git(Repo, "init", "-q", "-b", "main");
        Git(Repo, "config", "user.name", "t");
        Git(Repo, "config", "user.email", "t@example.com");
        Git(Repo, "config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(Repo, "README.md"), "x");
        Git(Repo, "add", "-A");
        Git(Repo, "commit", "-q", "-m", "init");

        var clock = new TickClock();
        var catalog = SampleRepo.Catalog(new HostLayout(Repo), text => edit is null ? Stubbed(text) : edit(Stubbed(text)));
        var loaded = new ProductYamlLoader(
            [catalog, new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
             new LeaseCommands(clock), new ActivityCriteriaCommands(clock), new LinkCommands(), new ScopeCommands(),
             new HierarchyCommands(), new GateCommands()],
            schemaRoot: Samples()).LoadCombined(File.ReadAllText(Path.Combine(Samples(), "agentworkflow.workflow.yaml")));
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var def = loaded.Value!;
        _store.Seed(new ItemSnapshot("F-1", "open", D((HierarchyFields.Type, "finding")), 0));
        _engine = EngineRig.Create(_store, def.Registry, def.Actions, def.ToEngineOptions(clock));
        _dispatcher = new Dispatcher(_engine, _store);
    }

    private async Task Claim()
    {
        var claimed = await _dispatcher.ClaimNext(new ClaimRequest("dev", "dev", "open", "submit", "F-1", D(("trigger", "claim"))), Ct);
        claimed.IsOk.ShouldBeTrue($"{claimed.Violation?.Code}: {claimed.Violation?.Message}");
    }

    private void Commit(string file, string text = "work")
    {
        var path = Path.Combine(Worktree, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        Git(Worktree, "add", "-A");
        Git(Worktree, "commit", "-q", "-m", file);
    }

    private Task<Outcome<FireResult>> Submit(string trigger) =>
        _engine.Fire(new Event("submit", "F-1", "dev", D(("trigger", trigger), ("actor", "dev"), ("output", D()))), Ct);

    private async Task<Violation> Refused(string trigger)
    {
        var result = await Submit(trigger);
        result.IsOk.ShouldBeFalse("the submit was accepted");
        var item = (await _store.Get("F-1", Ct))!;
        item.State.ShouldBe("open");
        item.Fields[LeaseFields.ClaimedBy].ShouldBe("dev");
        return result.Violation!;
    }

    private string[] Logged() => File.Exists(Calls) ? [.. File.ReadAllLines(Calls).Select(l => l.Trim())] : [];

    // TC28
    [Fact]
    public async Task The_claim_opens_a_branch_from_main_and_a_re_claim_reattaches_it_with_its_commits()
    {
        World();
        await Claim();
        Git(Worktree, "rev-parse", "--abbrev-ref", "HEAD").Trim().ShouldBe("task/F-1");
        Commit("src/A.cs");
        var tip = Git(Worktree, "rev-parse", "HEAD").Trim();

        var released = await _engine.Fire(new Event("submit", "F-1", "dev", D(("trigger", "release"), ("actor", "dev"), ("output", D()))), Ct);
        released.IsOk.ShouldBeTrue($"{released.Violation?.Code}: {released.Violation?.Message}");
        Git(Repo, "worktree", "remove", "--force", Worktree);
        await Claim();

        Git(Worktree, "rev-parse", "HEAD").Trim().ShouldBe(tip);
        Git(Worktree, "rev-parse", "--abbrev-ref", "HEAD").Trim().ShouldBe("task/F-1");
    }

    // TC29: all checks pass.
    [Fact]
    public async Task A_code_fix_that_passes_every_check_is_fixed_after_format_build_and_the_full_test_run()
    {
        World();
        await Claim();
        Commit("src/A.cs");

        var result = await Submit("fixed");

        result.IsOk.ShouldBeTrue($"{result.Violation?.Code}: {result.Violation?.Message}");
        (await _store.Get("F-1", Ct))!.State.ShouldBe("fixed");
        Logged().ShouldBe(["lint", "build", "run-tests"]);
    }

    // TC29
    [Theory]
    [InlineData("lint", "Lint check", 1)]
    [InlineData("build", "Build check", 2)]
    [InlineData("run-tests", "Test check", 3)]
    public async Task A_failing_check_refuses_the_fix_naming_it_and_stops_there(string check, string hint, int ran)
    {
        World();
        await Claim();
        Commit("src/A.cs");
        Commit(check + ".broken");

        var refused = await Refused("fixed");

        refused.Code.ShouldBe("command-failed");
        refused.Message.ShouldContain(check);
        refused.Message.ShouldContain(hint);
        Logged().ShouldBe(new[] { "lint", "build", "run-tests" }.Take(ran));
    }

    // Only the check under test gets the short timeout; the others keep the catalog values so load cannot time them out first.
    private static string ShortenTimeout(string catalog, string check) =>
        System.Text.RegularExpressions.Regex.Replace(catalog, "(\\n  " + System.Text.RegularExpressions.Regex.Escape(check) + ":\\n(?:.*\\n)*?    timeout: )\\S+", "${1}2s");

    // TC29
    [Fact]
    public async Task A_check_that_times_out_refuses_the_fix_naming_it()
    {
        World(edit: t => ShortenTimeout(t, "lint"));
        await Claim();
        Commit("src/A.cs");
        Commit("lint.sleep");

        var refused = await Refused("fixed");

        refused.Code.ShouldBe("command-timeout");
        refused.Message.ShouldContain("lint");
    }

    // TC29
    [Fact]
    public async Task A_fix_with_a_dirty_worktree_is_refused_before_any_check_runs()
    {
        World();
        await Claim();
        Commit("src/A.cs");
        File.WriteAllText(Path.Combine(Worktree, "new.txt"), "changed");

        var refused = await Refused("fixed");

        refused.Message.ShouldContain("worktree-clean");
        Logged().ShouldBeEmpty();
    }

    // TC30
    [Fact]
    public async Task A_docs_only_fix_is_fixed_light_and_runs_no_check()
    {
        World();
        await Claim();
        Commit("docs/a.md");

        var result = await Submit("fixed-light");

        result.IsOk.ShouldBeTrue($"{result.Violation?.Code}: {result.Violation?.Message}");
        (await _store.Get("F-1", Ct))!.State.ShouldBe("fixed");
        Logged().ShouldBeEmpty();
    }

    // TC31: an earlier code commit still in the net range refuses the light fix, whatever the last commit holds.
    [Fact]
    public async Task A_light_fix_is_refused_while_any_commit_of_the_branch_changed_code()
    {
        World();
        await Claim();
        Commit("src/X.cs");
        Commit("docs/a.md");

        var refused = await Refused("fixed-light");

        refused.Code.ShouldBe("out-of-scope-files");
        refused.Message.ShouldContain("src/X.cs");
        Logged().ShouldBeEmpty();
    }

    // TC32
    [Theory]
    [InlineData("fixed")]
    [InlineData("fixed-light")]
    public async Task A_fix_with_no_commits_is_refused_by_both_exits(string trigger)
    {
        World();
        await Claim();

        var refused = await Refused(trigger);

        refused.Code.ShouldBe("no-files");
        Logged().ShouldBeEmpty();
    }

    // TC32b: commits main gains after the branch forked are not the fix's files.
    [Fact]
    public async Task Code_that_main_gained_after_the_branch_forked_does_not_refuse_a_docs_only_fix()
    {
        World();
        await Claim();
        Commit("docs/a.md");
        File.WriteAllText(Path.Combine(Repo, "main.cs"), "m");
        Git(Repo, "add", "main.cs");
        Git(Repo, "commit", "-q", "-m", "main moves");

        var result = await Submit("fixed-light");

        result.IsOk.ShouldBeTrue($"{result.Violation?.Code}: {result.Violation?.Message}");
    }

    public static TheoryData<string> Names => new("agentworkflow.workflow.yaml", "agentworkflow.dogfood.workflow.yaml");

    // TC32c: the claim and both exits are listed, in order.
    [Theory]
    [MemberData(nameof(Names))]
    public void The_finding_claim_opens_the_branch_and_the_two_exits_list_their_checks(string name)
    {
        var text = File.ReadAllText(Path.Combine(Samples(), name)).ReplaceLineEndings("\n");

        text.ShouldContain("  finding:\n    initial: open");
        text.ShouldContain("claim: {roles: dev, before: [{command: open-worktree, with: {base: main}}, prune-worktrees, attach-worktree]}\n          release: {roles: [dev, human]}\n          ask: {roles: dev}\n          fixed:");
        Before(text, "fixed:\n            roles: dev\n            to: fixed").ShouldBe(
        [
            "{command: changed-files, with: {base: main}, as: changed}",
            "{command: paths-within, with: {paths: \"$changed\", set: all}}",
            "worktree-clean", "lint", "build", "run-tests",
        ]);
        Before(text, "fixed-light:\n            roles: dev\n            to: fixed").ShouldBe(
        [
            "{command: changed-files, with: {base: main}, as: changed}",
            "{command: paths-within, with: {paths: \"$changed\", set: docs}}",
        ]);
    }

    private static List<string> Before(string text, string header)
    {
        var at = text.IndexOf(header, StringComparison.Ordinal);
        at.ShouldBeGreaterThanOrEqualTo(0, header);
        var block = text[(at + header.Length)..];
        var match = Regex.Match(block, @"^\s*before:\n((?:\s+- .*\n)+)");
        match.Success.ShouldBeTrue(header);
        return [.. match.Groups[1].Value.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()[2..])];
    }
}
