using System.Text.RegularExpressions;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// The dev task submit of samples/agentworkflow.workflow.yaml on a real git repo with samples/commands.yaml: `submitted` refuses a dirty worktree and a failing
// lint, build or unfiltered test run; `submitted-light` runs none of them. Only lint, build and run-tests are stand-ins: each appends its name to calls.log,
// prints a test total for run-tests' output check, prints the content of a committed <name>.broken and fails while it sits in the worktree, and sleeps
// while a committed <name>.sleep sits there.
public sealed class SampleSubmitGateTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private sealed class TickClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "aw-submitgate-" + Guid.NewGuid().ToString("N"));

    private string Repo => Path.Combine(_root, "repo");

    private string Worktree => Path.Combine(Repo, "agents", "worktrees", "T-1");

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

    // Story S-1 in progress, task T-1 in backlog with the given scope, claimed by dev: the worktree is open on task/T-1.
    private async Task World(string scope = "**", Func<string, string>? edit = null)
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
        _store.Seed(new ItemSnapshot("S-1", "in-progress", D((HierarchyFields.Type, "story")), 0));
        _store.Seed(new ItemSnapshot("T-1", "backlog",
            D((HierarchyFields.Type, "task"), (HierarchyFields.Parent, "S-1"), ("scope", new List<object?> { scope })), 0));
        _engine = EngineRig.Create(_store, def.Registry, def.Actions, def.ToEngineOptions(clock));
        var claimed = await new Dispatcher(_engine, _store).ClaimNext(new ClaimRequest("dev", "dev", "backlog", "submit", "T-1", D(("trigger", "claim"))), Ct);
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

    private Task<Outcome<FireResult>> Submit(string trigger = "submitted") =>
        _engine.Fire(new Event("submit", "T-1", "dev", D(("trigger", trigger), ("actor", "dev"), ("output", D()))), Ct);

    private async Task<Violation> Refused(string trigger = "submitted")
    {
        var result = await Submit(trigger);
        result.IsOk.ShouldBeFalse("the submit was accepted");
        var item = (await _store.Get("T-1", Ct))!;
        item.State.ShouldBe("backlog");
        item.Fields[LeaseFields.ClaimedBy].ShouldBe("dev");
        return result.Violation!;
    }

    private string[] Logged() => File.Exists(Calls) ? [.. File.ReadAllLines(Calls).Select(l => l.Trim())] : [];

    // TC26
    [Fact]
    public async Task A_submit_that_passes_every_check_moves_to_review_after_format_build_and_the_full_test_run()
    {
        await World();
        Commit("src/A.cs");

        var result = await Submit();

        result.IsOk.ShouldBeTrue($"{result.Violation?.Code}: {result.Violation?.Message}");
        (await _store.Get("T-1", Ct))!.State.ShouldBe("in-review");
        Logged().ShouldBe(["lint", "build", "run-tests"]);
    }

    // TC20, TC21, TC22, TC23
    [Theory]
    [InlineData("lint", "Lint check", 1)]
    [InlineData("build", "Build check", 2)]
    [InlineData("run-tests", "Test check", 3)]
    public async Task A_failing_check_refuses_the_submit_naming_it_and_stops_there(string check, string hint, int ran)
    {
        await World();
        Commit("src/A.cs");
        Commit(check + ".broken");

        var refused = await Refused();

        refused.Code.ShouldBe("command-failed");
        refused.Message.ShouldContain(check);
        refused.Message.ShouldContain(hint);
        Logged().ShouldBe(new[] { "lint", "build", "run-tests" }.Take(ran));
    }

    // TC20-TC22: the shipped report-lines patterns quote the failing line even when more than 1 KiB of other output follows it.
    [Theory]
    [InlineData("lint", "src/A.cs(3,1): error WHITESPACE: Fix whitespace formatting.")]
    [InlineData("build", "src/A.cs(9,5): error CS1002: ; expected [/w/X.csproj]")]
    [InlineData("run-tests", "  Failed Fixture.A.Fails [12 ms]")]
    public async Task A_refusal_quotes_the_failing_line_that_the_output_tail_does_not_reach(string check, string failing)
    {
        await World();
        Commit("src/A.cs");
        var noise = string.Join('\n', Enumerable.Range(0, 200).Select(i => $"  Passed Fixture.B.Ok{i} [1 ms]"));
        Commit(check + ".broken", failing + "\n" + noise + "\n");

        var refused = await Refused();

        refused.Message.ShouldContain(" matched: ");
        refused.Message[refused.Message.IndexOf(" matched: ", StringComparison.Ordinal)..].ShouldContain(failing.Trim());
    }

    // Only the check under test gets the short timeout; the others keep the catalog values so load cannot time them out first.
    private static string ShortenTimeout(string catalog, string check) =>
        System.Text.RegularExpressions.Regex.Replace(catalog, "(\\n  " + System.Text.RegularExpressions.Regex.Escape(check) + ":\\n(?:.*\\n)*?    timeout: )\\S+", "${1}2s");

    // TC24
    [Theory]
    [InlineData("lint")]
    [InlineData("build")]
    [InlineData("run-tests")]
    public async Task A_check_that_times_out_refuses_the_submit_naming_it(string check)
    {
        await World(edit: t => ShortenTimeout(t, check));
        Commit("src/A.cs");
        Commit(check + ".sleep");

        var refused = await Refused();

        refused.Code.ShouldBe("command-timeout");
        refused.Message.ShouldContain(check);
        refused.Message.ShouldContain("timed out");
    }

    // TC27a
    [Theory]
    [InlineData("untracked")]
    [InlineData("modified")]
    public async Task A_dirty_worktree_is_refused_before_any_check_runs(string kind)
    {
        await World();
        Commit("src/A.cs");
        File.WriteAllText(Path.Combine(Worktree, kind == "modified" ? "src/A.cs" : "new.txt"), "changed");

        var refused = await Refused();

        refused.Message.ShouldContain("worktree-clean");
        Logged().ShouldBeEmpty();
    }

    // TC25
    [Fact]
    public async Task A_docs_only_task_submits_light_and_runs_no_check()
    {
        await World("docs/**/*.md");
        Commit("docs/a.md");

        var result = await Submit("submitted-light");

        result.IsOk.ShouldBeTrue($"{result.Violation?.Code}: {result.Violation?.Message}");
        (await _store.Get("T-1", Ct))!.State.ShouldBe("done");
        Logged().ShouldBeEmpty();
    }

    public static TheoryData<string> Names => new("agentworkflow.workflow.yaml", "agentworkflow.dogfood.workflow.yaml");

    // TC27: the check list, its order and the absence of a test filter.
    [Theory]
    [MemberData(nameof(Names))]
    public void The_task_submit_lists_scope_then_clean_lint_build_and_the_unfiltered_test_run_and_the_light_submit_only_scope_and_tree_checks(string name)
    {
        var text = File.ReadAllText(Path.Combine(Samples(), name)).ReplaceLineEndings("\n");

        Before(text, "submitted:\n            roles: dev\n            to: in-review\n            if: {scope-outside: [docs]}").ShouldBe(
        [
            "{command: task-changed-files, with: {base: main, story: \"agents/worktrees/{item.parent}\"}, as: changed}",
            "{command: scope-offenders, with: {paths: \"$changed\"}}",
            "worktree-clean", "{command: tree-matches, with: {ref: \"{branch}\"}}", "lint", "build", "run-tests",
        ]);
        Before(text, "submitted-light:\n            roles: dev\n            to: merging\n            if: {scope-within: [docs]}").ShouldBe(
        [
            "{command: task-changed-files, with: {base: main, story: \"agents/worktrees/{item.parent}\"}, as: changed}",
            "{command: scope-offenders, with: {paths: \"$changed\"}}",
            "worktree-clean", "{command: tree-matches, with: {ref: \"{branch}\"}}",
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
