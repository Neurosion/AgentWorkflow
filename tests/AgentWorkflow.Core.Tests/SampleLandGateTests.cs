using Shouldly;
namespace AgentWorkflow.Core.Tests;

// The landing of samples/agentworkflow.workflow.yaml on a real git repo with samples/commands.yaml: `landed` and `quick-landed` merge main into the landing
// branch in its own worktree, check the merged tree, and move main only at merge-branch. Lint, build and run-tests are stand-ins: each prints a test total
// and fails when the checked tree holds a committed <name>.broken.
public sealed class SampleLandGateTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private sealed class TickClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "aw-landgate-" + Guid.NewGuid().ToString("N"));

    private string Repo => Path.Combine(_root, "repo");

    private string Worktree => Path.Combine(Repo, "agents", "worktrees", "S-1");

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
        return output.Trim();
    }

    private static string Stub(string name) =>
        "      name: git\n"
        + "      args: [-C, \"{worktree}\", -c, 'alias.stub=!f() { echo \"total: 1\"; test ! -f \"$1.broken\"; }; f', stub, " + name + "]";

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

    private static void Commit(string dir, string file, string text)
    {
        File.WriteAllText(Path.Combine(dir, file), text);
        Git(dir, "add", "-A");
        Git(dir, "commit", "-q", "-m", file);
    }

    private InMemoryStateStore _store = new();
    private PlanningEngine _engine = null!;

    // Story S-1 in `merging`, claimed, with every review passed; the landing branch agents/worktrees/S-1 holds one commit of work, and its worktree is
    // open or, with openWorktree false, absent.
    private async Task World(bool openWorktree = true)
    {
        Directory.CreateDirectory(Repo);
        Git(Repo, "init", "-q", "-b", "main");
        Git(Repo, "config", "user.name", "t");
        Git(Repo, "config", "user.email", "t@example.com");
        Git(Repo, "config", "commit.gpgsign", "false");
        Commit(Repo, "README.md", "readme");
        Git(Repo, "worktree", "add", "-q", "-b", "agents/worktrees/S-1", Worktree);
        Commit(Worktree, "story.txt", "work");
        if (!openWorktree) Git(Repo, "worktree", "remove", Worktree);

        var clock = new TickClock();
        var catalog = SampleRepo.Catalog(new HostLayout(Repo), Stubbed);
        var loaded = new ProductYamlLoader(
            [catalog, new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
             new LeaseCommands(clock), new ActivityCriteriaCommands(clock), new LinkCommands(), new ScopeCommands(),
             new HierarchyCommands(), new GateCommands()],
            schemaRoot: Samples()).LoadCombined(File.ReadAllText(Path.Combine(Samples(), "agentworkflow.workflow.yaml")));
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var def = loaded.Value!;
        _store.Seed(new ItemSnapshot("S-1", "merging",
            D((HierarchyFields.Type, "story"), ("criteria", new List<object?> { D(("id", "AC1"), ("text", "done")) })), 0));
        _store.Seed(new ItemSnapshot("T-1", "done", D((HierarchyFields.Type, "task"), (HierarchyFields.Parent, "S-1")), 0));
        _store.Seed(new ItemSnapshot("R-1", "passed", D((HierarchyFields.Type, "code-review"), (HierarchyFields.Parent, "S-1")), 0));
        _store.Seed(new ItemSnapshot("R-2", "passed", D((HierarchyFields.Type, "security-review"), (HierarchyFields.Parent, "S-1")), 0));
        _engine = EngineRig.Create(_store, def.Registry, def.Actions, def.ToEngineOptions(clock));
        var claimed = await _engine.Fire(new Event("submit", "S-1", "dev", D(("trigger", "claim"), ("actor", "dev"))), Ct);
        claimed.IsOk.ShouldBeTrue($"{claimed.Violation?.Code}: {claimed.Violation?.Message}");
    }

    private Task<Outcome<FireResult>> Land() =>
        _engine.Fire(new Event("submit", "S-1", "dev", D(("trigger", "landed"), ("actor", "dev"))), Ct);

    private async Task<Violation> Refused(string main)
    {
        var result = await Land();
        result.IsOk.ShouldBeFalse("the landing was accepted");
        (await _store.Get("S-1", Ct))!.State.ShouldBe("merging");
        Git(Repo, "rev-parse", "refs/heads/main").ShouldBe(main);
        return result.Violation!;
    }

    // TC33
    [Fact]
    public async Task A_conflict_with_main_is_refused_naming_the_file_before_the_worktree_changes_and_main_stays()
    {
        await World();
        Commit(Repo, "story.txt", "other");
        var main = Git(Repo, "rev-parse", "refs/heads/main");
        var tip = Git(Worktree, "rev-parse", "HEAD");

        var refused = await Refused(main);

        refused.Message.ShouldContain("story.txt");
        Git(Worktree, "rev-parse", "HEAD").ShouldBe(tip);
        Git(Worktree, "status", "--porcelain").ShouldBeEmpty("no merge was started");
    }

    // TC34
    [Fact]
    public async Task A_missing_landing_branch_is_refused_naming_the_ref()
    {
        await World(openWorktree: false);
        Git(Repo, "branch", "-m", "agents/worktrees/S-1", "elsewhere");
        var main = Git(Repo, "rev-parse", "refs/heads/main");

        var refused = await Refused(main);

        refused.Message.ShouldContain("agents/worktrees/S-1");
    }

    // TC35, TC36, TC37
    [Theory]
    [InlineData("lint")]
    [InlineData("build")]
    [InlineData("run-tests")]
    public async Task A_check_failing_only_on_the_merged_tree_is_refused_naming_the_check_and_main_stays(string check)
    {
        await World();
        Commit(Repo, check + ".broken", "main broke it");
        var main = Git(Repo, "rev-parse", "refs/heads/main");

        var refused = await Refused(main);

        refused.Message.ShouldContain("'" + check + "'");
        Git(Worktree, "rev-parse", "--abbrev-ref", "HEAD").ShouldBe("agents/worktrees/S-1");
    }

    // TC40d
    [Fact]
    public async Task An_uncommitted_file_in_the_landing_worktree_is_refused_before_main_is_merged_in()
    {
        await World();
        File.WriteAllText(Path.Combine(Worktree, "dirty.txt"), "x");
        Commit(Repo, "other.txt", "main moved");
        var main = Git(Repo, "rev-parse", "refs/heads/main");
        var tip = Git(Worktree, "rev-parse", "HEAD");

        var refused = await Refused(main);

        refused.Message.ShouldContain("uncommitted");
        Git(Worktree, "rev-parse", "HEAD").ShouldBe(tip);
    }

    // TC40
    [Fact]
    public async Task A_merged_tree_that_passes_lands_with_main_holding_the_checked_tree()
    {
        await World();
        Commit(Repo, "other.txt", "main moved");

        var landed = await Land();

        landed.IsOk.ShouldBeTrue($"{landed.Violation?.Code}: {landed.Violation?.Message}");
        (await _store.Get("S-1", Ct))!.State.ShouldBe("done");
        File.ReadAllText(Path.Combine(Repo, "story.txt")).ShouldBe("work");
        File.ReadAllText(Path.Combine(Repo, "other.txt")).ShouldBe("main moved");
        Git(Repo, "log", "-1", "--format=%p").Split(' ').Length.ShouldBe(2, "a --no-ff merge commit");
    }
}
