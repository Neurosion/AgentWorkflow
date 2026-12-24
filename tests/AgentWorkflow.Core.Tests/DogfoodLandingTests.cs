using System.Diagnostics;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// samples/agentworkflow.workflow.yaml + samples/commands.yaml on a real git repo: a story in-review waits on its reviews (reviews-passed),
// is approved into `merging`, and `landed` merges agents/worktrees/<id> into the repo's checked-out branch (merge-branch) before it is done.
public sealed class DogfoodLandingTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "aw-landing-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        // Git marks object files read-only on Windows.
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
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.ShouldBe(0, error);
        return output.Trim();
    }

    private static void CommitFile(string dir, string file, string text)
    {
        File.WriteAllText(Path.Combine(dir, file), text);
        Git(dir, "add", "-A");
        Git(dir, "commit", "-q", "-m", file);
    }

    private WorkflowService Service { get; set; } = null!;

    private string Repo => Path.Combine(_root, "repo");

    private string Worktree => Path.Combine(Repo, "agents", "worktrees", "S-1");

    // Lint, build and run-tests as stand-ins that pass and print a test total: the fixture repo holds no project. The landing checks themselves are
    // covered by SampleLandGateTests.
    private static string StubChecks(string catalog)
    {
        const string Stub = "      name: git\n      args: [-C, \"{worktree}\", -c, 'alias.stub=!echo total: 1', stub]";
        var text = catalog.ReplaceLineEndings("\n");
        foreach (var real in new[]
        {
            "      name: dotnet\n      args: [format, --verify-no-changes]",
            "      name: dotnet\n      args: [build, --nologo, -warnaserror]",
            "      name: dotnet\n      args:\n        - test\n        - {if: filter, args: [--filter, \"{filter}\", \"-p:VSTestCLIRunSettings=xUnit.DiagnosticMessages=true\", \"-p:VSTestLogger=console%3Bverbosity=normal\"]}\n"
                + "        - {unless: filter, args: [\"-p:VSTestCLIRunSettings=RunConfiguration.TreatNoTestsAsError=true\"]}",
        })
        {
            text.ShouldContain(real);
            text = text.Replace(real, Stub, StringComparison.Ordinal);
        }

        return text;
    }

    // A repo on `main` and a worktree on agents/worktrees/S-1 holding one commit of the story's work.
    private (PlanningEngine Engine, InMemoryStateStore Store) World(
        string storyState, string storyFile = "story.txt", string workflow = "agentworkflow.workflow.yaml", string branch = "agents/worktrees/S-1",
        Func<string, string>? catalogText = null)
    {
        Directory.CreateDirectory(Repo);
        Git(Repo, "init", "-q", "-b", "main");
        Git(Repo, "config", "user.name", "t");
        Git(Repo, "config", "user.email", "t@example.com");
        Git(Repo, "config", "commit.gpgsign", "false");
        CommitFile(Repo, "README.md", "readme");
        ReviewCheckoutCleanupTests.CopyCleanupKit(Repo);
        Git(Repo, "worktree", "add", "-q", "-b", branch, Worktree);
        CommitFile(Worktree, storyFile, "work");

        var clock = new FixedClock();
        var samples = Samples();
        var catalog = SampleRepo.Catalog(new HostLayout(Repo), catalogText ?? StubChecks);
        var loaded = new ProductYamlLoader(
            [catalog, new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
             new LeaseCommands(clock), new ActivityCriteriaCommands(clock), new LinkCommands(), new ScopeCommands(),
             new HierarchyCommands(), new GateCommands()],
            schemaRoot: samples).LoadCombined(File.ReadAllText(Path.Combine(samples, workflow)));
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var def = loaded.Value!;
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("S-1", storyState,
            D((HierarchyFields.Type, "story"), ("criteria", new List<object?> { D(("id", "AC1"), ("text", "done")) })), 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(clock));
        Service = new WorkflowService(engine, store, new Dispatcher(engine, store), new Dictionary<string, IReadOnlyList<ClaimRoute>>(), def.Derived, store, clock);
        return (engine, store);
    }

    private static void Child(InMemoryStateStore store, string id, string type, string state) =>
        store.Seed(new ItemSnapshot(id, state, D((HierarchyFields.Type, type), (HierarchyFields.Parent, "S-1")), 0));

    // `settled` needs at least one done task; reviews passed.
    private static void Settled(InMemoryStateStore store)
    {
        Child(store, "T-1", "task", "done");
        Child(store, "R-1", "code-review", "passed");
        Child(store, "R-2", "security-review", "passed");
    }

    private static Task<Outcome<FireResult>> Fire(PlanningEngine engine, string trigger, string role) =>
        engine.Fire(new Event("submit", "S-1", role, D(("trigger", trigger), ("actor", "a"))), Ct);

    [Fact]
    public async Task Approval_waits_for_every_review_to_pass()
    {
        var (engine, store) = World("in-review");
        Child(store, "R-1", "code-review", "passed");
        Child(store, "R-2", "security-review", "changes-requested");

        var refused = await Fire(engine, "approved", "human");

        refused.IsOk.ShouldBeFalse();
        refused.Violation!.Code.ShouldBe("children-incomplete");
        (await store.Get("S-1", Ct))!.State.ShouldBe("in-review");
    }

    [Fact]
    public async Task Approval_moves_a_story_with_passed_or_obsolete_reviews_to_merging()
    {
        var (engine, store) = World("in-review");
        Child(store, "R-1", "code-review", "passed");
        Child(store, "R-2", "security-review", "passed");
        Child(store, "R-3", "code-review", "obsolete");

        var approved = await Fire(engine, "approved", "human");

        approved.IsOk.ShouldBeTrue($"{approved.Violation?.Code}: {approved.Violation?.Message}");
        (await store.Get("S-1", Ct))!.State.ShouldBe("merging");
    }

    [Fact]
    public async Task Closing_without_a_change_also_waits_for_the_tasks_and_is_human_only()
    {
        var (engine, store) = World("in-review");
        Child(store, "R-1", "code-review", "passed");
        Child(store, "T-1", "task", "backlog");

        var dev = await Fire(engine, "closed-no-change", "dev");
        var open = await Fire(engine, "closed-no-change", "human");

        dev.IsOk.ShouldBeFalse();
        open.IsOk.ShouldBeFalse();
        open.Violation!.Code.ShouldBe("children-incomplete");
        (await store.Get("S-1", Ct))!.State.ShouldBe("in-review");
    }

    [Fact]
    public async Task Landing_merges_the_story_branch_into_main_then_cleans_up_and_finishes_the_story()
    {
        var (engine, store) = World("merging");
        Settled(store);
        Git(Repo, "worktree", "add", "-q", "-b", "task/S-1.a", Path.Combine(Repo, "agents", "worktrees", "S-1.a"));
        Git(Repo, "worktree", "add", "-q", "--detach", Path.Combine(Repo, "agents", "worktrees", "rv-S-1.a"), "HEAD");
        (await Fire(engine, "claim", "dev")).IsOk.ShouldBeTrue();

        var landed = await Fire(engine, "landed", "dev");

        landed.IsOk.ShouldBeTrue($"{landed.Violation?.Code}: {landed.Violation?.Message}");
        landed.Value!.AfterFailures.ShouldBeEmpty();
        (await store.Get("S-1", Ct))!.State.ShouldBe("done");
        Directory.Exists(Path.Combine(Repo, "agents", "worktrees", "S-1.a")).ShouldBeFalse("task worktree removed at landing");
        Directory.Exists(Path.Combine(Repo, "agents", "worktrees", "rv-S-1.a")).ShouldBeFalse("review checkout removed at landing");
        File.ReadAllText(Path.Combine(Repo, "story.txt")).ShouldBe("work");
        Git(Repo, "log", "-1", "--format=%p").Split(' ').Length.ShouldBe(2, "a --no-ff merge commit");
        Directory.Exists(Worktree).ShouldBeFalse("worktree removed after the merge");
        Git(Repo, "branch", "--list", "agents/worktrees/S-1").ShouldBeEmpty("branch deleted after the merge");
    }

    private void AddTaskWorktree(string name, string branch) =>
        Git(Repo, "worktree", "add", "-q", "-b", branch, Path.Combine(Repo, "agents", "worktrees", name));

    private static void Disposable(string worktree)
    {
        foreach (var dir in new[] { ".scratch", "bin", "obj" })
        {
            Directory.CreateDirectory(Path.Combine(worktree, dir));
            File.WriteAllText(Path.Combine(worktree, dir, "x.txt"), "x");
        }
    }

    [Fact]
    public async Task Landing_removes_a_task_worktree_holding_only_scratch_bin_and_obj_and_leaves_a_look_alike()
    {
        var (engine, store) = World("merging");
        Settled(store);
        AddTaskWorktree("S-1.a", "task/S-1.a");
        AddTaskWorktree("S-10.x", "task/S-10.x");
        Disposable(Path.Combine(Repo, "agents", "worktrees", "S-1.a"));
        (await Fire(engine, "claim", "dev")).IsOk.ShouldBeTrue();

        var landed = await Fire(engine, "landed", "dev");

        landed.IsOk.ShouldBeTrue($"{landed.Violation?.Code}: {landed.Violation?.Message}");
        landed.Value!.AfterFailures.ShouldBeEmpty();
        Directory.Exists(Path.Combine(Repo, "agents", "worktrees", "S-1.a")).ShouldBeFalse();
        Directory.Exists(Path.Combine(Repo, "agents", "worktrees", "S-10.x")).ShouldBeTrue("S-10.x is not a task of S-1");
    }

    [Fact]
    public async Task A_dirty_task_worktree_at_landing_is_kept_and_filed_as_an_open_flag_under_the_story()
    {
        var (engine, store) = World("merging");
        Settled(store);
        AddTaskWorktree("S-1.a", "task/S-1.a");
        File.WriteAllText(Path.Combine(Repo, "agents", "worktrees", "S-1.a", "README.md"), "edited");
        (await Fire(engine, "claim", "dev")).IsOk.ShouldBeTrue();

        var landed = await Fire(engine, "landed", "dev");

        landed.IsOk.ShouldBeTrue($"{landed.Violation?.Code}: {landed.Violation?.Message}");
        landed.Value!.AfterFailures.ShouldBeEmpty();
        (await store.Get("S-1", Ct))!.State.ShouldBe("done");
        Directory.Exists(Path.Combine(Repo, "agents", "worktrees", "S-1.a")).ShouldBeTrue();
        File.ReadAllText(Path.Combine(Repo, "agents", "worktrees", "S-1.a", "README.md")).ShouldBe("edited");
        var flag = (await OpenFlags(store)).ShouldHaveSingleItem();
        Parent(flag).ShouldBe("S-1");
        FlagText(flag).ShouldContain("agents/worktrees/S-1.a");
        FlagText(flag).ShouldContain("unsaved changes to tracked files");
    }

    [Fact]
    public async Task A_flag_under_a_landed_story_shows_the_derived_blocked_label_and_keeps_the_state_done()
    {
        var (engine, store) = World("merging");
        Settled(store);
        AddTaskWorktree("S-1.a", "task/S-1.a");
        File.WriteAllText(Path.Combine(Repo, "agents", "worktrees", "S-1.a", "README.md"), "edited");
        (await Fire(engine, "claim", "dev")).IsOk.ShouldBeTrue();
        (await Fire(engine, "landed", "dev")).IsOk.ShouldBeTrue();

        var view = await Service.GetItem("S-1", "dev", "me", Ct);

        view.IsOk.ShouldBeTrue(view.Violation?.Message);
        view.Value!.Item.State.ShouldBe("done");
        view.Value.Derived!.ShouldBe(["blocked"]);
        var flag = (await OpenFlags(store)).Single();
        Parent(flag).ShouldBe("S-1");
    }

    [Fact]
    public async Task A_dirty_review_checkout_at_landing_is_kept_and_filed_as_an_open_flag_naming_it()
    {
        var (engine, store) = World("merging");
        Settled(store);
        var rv = Path.Combine(Repo, "agents", "worktrees", "rv-S-1.a");
        Git(Repo, "worktree", "add", "-q", "--detach", rv, "HEAD");
        File.WriteAllText(Path.Combine(rv, "stray.txt"), "x");
        (await Fire(engine, "claim", "dev")).IsOk.ShouldBeTrue();

        var landed = await Fire(engine, "landed", "dev");

        landed.IsOk.ShouldBeTrue($"{landed.Violation?.Code}: {landed.Violation?.Message}");
        landed.Value!.AfterFailures.ShouldBeEmpty();
        (await store.Get("S-1", Ct))!.State.ShouldBe("done");
        Directory.Exists(rv).ShouldBeTrue();
        FlagText((await OpenFlags(store)).ShouldHaveSingleItem()).ShouldContain("agents/worktrees/rv-S-1.a");
    }

    [Fact]
    public async Task Landing_cleans_artifact_and_merged_copies_and_flags_only_the_dirty_one_without_touching_other_stories()
    {
        var (engine, store) = World("merging");
        Settled(store);
        AddTaskWorktree("S-1.a", "task/S-1.a");
        AddTaskWorktree("S-1.c", "task/S-1.c");
        AddTaskWorktree("S-10", "task/S-10");
        AddTaskWorktree("S-10.a", "task/S-10.a");
        var a = Path.Combine(Repo, "agents", "worktrees", "S-1.a");
        Directory.CreateDirectory(Path.Combine(a, "artifacts"));
        File.WriteAllText(Path.Combine(a, "artifacts", "x.txt"), "x");
        File.WriteAllText(Path.Combine(Repo, "agents", "worktrees", "S-1.c", "README.md"), "edited");
        var tenHead = Git(Path.Combine(Repo, "agents", "worktrees", "S-10"), "rev-parse", "HEAD");
        (await Fire(engine, "claim", "dev")).IsOk.ShouldBeTrue();

        var landed = await Fire(engine, "landed", "dev");

        landed.IsOk.ShouldBeTrue($"{landed.Violation?.Code}: {landed.Violation?.Message}");
        landed.Value!.AfterFailures.ShouldBeEmpty();
        Directory.Exists(a).ShouldBeFalse();
        Git(Repo, "branch", "--list", "task/S-1.a").ShouldBeEmpty();
        Directory.Exists(Path.Combine(Repo, "agents", "worktrees", "S-1.c")).ShouldBeTrue();
        Git(Repo, "branch", "--list", "task/S-1.c").ShouldNotBeEmpty();
        var flag = (await OpenFlags(store)).ShouldHaveSingleItem();
        FlagText(flag).ShouldContain("agents/worktrees/S-1.c");
        Directory.Exists(Path.Combine(Repo, "agents", "worktrees", "S-10")).ShouldBeTrue();
        Directory.Exists(Path.Combine(Repo, "agents", "worktrees", "S-10.a")).ShouldBeTrue();
        Git(Path.Combine(Repo, "agents", "worktrees", "S-10"), "rev-parse", "HEAD").ShouldBe(tenHead);
    }

    [Fact]
    public async Task A_cleanup_script_that_cannot_run_is_unfired_and_files_no_flag_while_the_landing_stands()
    {
        var (engine, store) = World("merging");
        Settled(store);
        File.Delete(Path.Combine(Repo, "scripts", "clean-merged-worktrees.ps1"));
        (await Fire(engine, "claim", "dev")).IsOk.ShouldBeTrue();

        var landed = await Fire(engine, "landed", "dev");

        landed.IsOk.ShouldBeTrue($"{landed.Violation?.Code}: {landed.Violation?.Message}");
        landed.Value!.AfterFailures.Select(f => f.Command).ShouldBe(["clean-task-worktrees"]);
        (await store.Get("S-1", Ct))!.State.ShouldBe("done");
        (await OpenFlags(store)).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_obsolete_story_loses_every_clean_work_copy_with_no_flag_and_leaves_other_stories_alone()
    {
        var (engine, store) = World("in-progress");
        AddTaskWorktree("S-1.a", "task/S-1.a");
        AddTaskWorktree("S-1.b", "task/S-1.b");
        AddTaskWorktree("S-10.a", "task/S-10.a");
        var rv = Path.Combine(Repo, "agents", "worktrees", "rv-S-1.a");
        Git(Repo, "worktree", "add", "-q", "--detach", rv, "HEAD");

        var obsoleted = await Fire(engine, "obsoleted", "human");

        obsoleted.IsOk.ShouldBeTrue($"{obsoleted.Violation?.Code}: {obsoleted.Violation?.Message}");
        obsoleted.Value!.AfterFailures.ShouldBeEmpty();
        (await store.Get("S-1", Ct))!.State.ShouldBe("obsolete");
        Directory.Exists(Worktree).ShouldBeFalse();
        Directory.Exists(Path.Combine(Repo, "agents", "worktrees", "S-1.a")).ShouldBeFalse();
        Directory.Exists(Path.Combine(Repo, "agents", "worktrees", "S-1.b")).ShouldBeFalse();
        Directory.Exists(rv).ShouldBeFalse();
        Directory.Exists(Path.Combine(Repo, "agents", "worktrees", "S-10.a")).ShouldBeTrue();
        (await OpenFlags(store)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_obsolete_task_with_unsaved_work_keeps_the_copy_and_files_an_open_flag_under_the_task(bool retired)
    {
        var (engine, store) = World("in-progress");
        AddTaskWorktree("S-1.a", "task/S-1.a");
        var copy = Path.Combine(Repo, "agents", "worktrees", "S-1.a");
        File.WriteAllText(Path.Combine(copy, "notes.txt"), "keep");
        store.Seed(new ItemSnapshot("S-1.a", "backlog", D((HierarchyFields.Type, "task"), (HierarchyFields.Parent, "S-1")), 0));

        var ended = await FireOn(engine, "S-1.a", retired ? "retired" : "obsoleted", retired ? "architect" : "human");

        ended.IsOk.ShouldBeTrue($"{ended.Violation?.Code}: {ended.Violation?.Message}");
        ended.Value!.AfterFailures.ShouldBeEmpty();
        (await store.Get("S-1.a", Ct))!.State.ShouldBe("obsolete");
        File.ReadAllText(Path.Combine(copy, "notes.txt")).ShouldBe("keep");
        var flag = (await OpenFlags(store)).ShouldHaveSingleItem();
        Parent(flag).ShouldBe("S-1.a");
        FlagText(flag).ShouldContain("agents/worktrees/S-1.a");
        FlagText(flag).ShouldContain("untracked files");
    }

    [Fact]
    public async Task An_obsolete_task_loses_its_clean_copy_but_keeps_its_branch_and_commits_with_no_flag_and_siblings_stay()
    {
        var (engine, store) = World("in-progress");
        AddTaskWorktree("S-1.a", "task/S-1.a");
        AddTaskWorktree("S-1.b", "task/S-1.b");
        var copy = Path.Combine(Repo, "agents", "worktrees", "S-1.a");
        CommitFile(copy, "unique.txt", "u");
        var siblingHead = Git(Path.Combine(Repo, "agents", "worktrees", "S-1.b"), "rev-parse", "HEAD");
        store.Seed(new ItemSnapshot("S-1.a", "backlog", D((HierarchyFields.Type, "task"), (HierarchyFields.Parent, "S-1")), 0));

        var ended = await FireOn(engine, "S-1.a", "obsoleted", "human");

        ended.IsOk.ShouldBeTrue($"{ended.Violation?.Code}: {ended.Violation?.Message}");
        ended.Value!.AfterFailures.ShouldBeEmpty();
        Directory.Exists(copy).ShouldBeFalse();
        Git(Repo, "rev-list", "main..task/S-1.a").ShouldNotBeEmpty("the unique commit survives on its branch");
        (await OpenFlags(store)).ShouldBeEmpty();
        Git(Path.Combine(Repo, "agents", "worktrees", "S-1.b"), "rev-parse", "HEAD").ShouldBe(siblingHead);
        Git(Repo, "branch", "--list", "task/S-1.b").ShouldNotBeEmpty();
    }

    [Fact]
    public async Task Assistant_isolation_copies_are_never_touched_by_landing_or_obsoleting()
    {
        var (engine, store) = World("merging");
        Settled(store);
        var assistant = Path.Combine(Repo, ".claude", "worktrees", "agent-abc");
        Git(Repo, "worktree", "add", "-q", "-b", "worktree-agent-abc", assistant);
        (await Fire(engine, "claim", "dev")).IsOk.ShouldBeTrue();

        (await Fire(engine, "landed", "dev")).IsOk.ShouldBeTrue();

        Directory.Exists(assistant).ShouldBeTrue();
        Git(Repo, "branch", "--list", "worktree-agent-abc").ShouldNotBeEmpty();
        (await OpenFlags(store)).ShouldBeEmpty();
    }

    private static Task<Outcome<FireResult>> FireOn(PlanningEngine engine, string id, string trigger, string role) =>
        engine.Fire(new Event("submit", id, role, D(("trigger", trigger), ("actor", "a"))), Ct);

    private static async Task<IReadOnlyList<ItemSnapshot>> OpenFlags(InMemoryStateStore store) =>
        [.. (await store.Find(new ItemFilter(States: ["open"], Fields: D((HierarchyFields.Type, "flag"))), Ct))];

    private static string Parent(ItemSnapshot flag) => flag.Fields[HierarchyFields.Parent]!.ToString()!;

    private static string FlagText(ItemSnapshot flag) => string.Join(" | ", flag.Fields.Values.Select(v => v?.ToString()));

    [Fact]
    public async Task A_merge_conflict_leaves_the_story_in_merging_and_main_untouched()
    {
        var (engine, store) = World("merging", storyFile: "clash.txt");
        Settled(store);
        CommitFile(Repo, "clash.txt", "other");
        var head = Git(Repo, "rev-parse", "HEAD");
        (await Fire(engine, "claim", "dev")).IsOk.ShouldBeTrue();

        var landed = await Fire(engine, "landed", "dev");

        landed.IsOk.ShouldBeFalse();
        (await store.Get("S-1", Ct))!.State.ShouldBe("merging");
        Git(Repo, "rev-parse", "HEAD").ShouldBe(head);
        Git(Worktree, "status", "--porcelain").ShouldBeEmpty("no merge was started in the landing worktree");
    }

    private const string PackLocalArgs = "args: [-NoProfile, -NonInteractive, -File, \"{repo}/scripts/pack-local.ps1\"]";

    // The build workflow's pack-local with its script swapped for an inline stub.
    private static Func<string, string> PackStub(string script) => text =>
    {
        text.ShouldContain(PackLocalArgs);
        return text.Replace(PackLocalArgs, $"args: [-NoProfile, -NonInteractive, -Command, \"{script}\"]");
    };

    private (PlanningEngine Engine, InMemoryStateStore Store) BuildWorld(string packScript)
    {
        var world = World("ready-to-land", workflow: "agentworkflow-build.workflow.yaml", branch: "task/S-1", catalogText: PackStub(packScript));
        return world;
    }

    [Fact]
    public async Task The_build_workflow_packs_locally_last_after_the_worktree_and_branch_are_gone()
    {
        // The stub records whether the worktree and branch still exist when it runs.
        var (engine, store) = BuildWorld("Set-Content '{repo}/packed.txt' ((Test-Path '{worktree}').ToString())");

        var landed = await Fire(engine, "landed", "human");

        landed.IsOk.ShouldBeTrue($"{landed.Violation?.Code}: {landed.Violation?.Message}");
        landed.Value!.AfterFailures.ShouldBeEmpty();
        (await store.Get("S-1", Ct))!.State.ShouldBe("done");
        File.ReadAllText(Path.Combine(Repo, "packed.txt")).Trim().ShouldBe("False", "pack-local ran after remove-worktree");
        Git(Repo, "branch", "--list", "task/S-1").ShouldBeEmpty("branch deleted before pack-local");
    }

    [Fact]
    public async Task A_failing_pack_is_reported_unfired_and_the_merge_stands()
    {
        var (engine, store) = BuildWorld("exit 3");

        var landed = await Fire(engine, "landed", "human");

        landed.IsOk.ShouldBeTrue($"{landed.Violation?.Code}: {landed.Violation?.Message}");
        landed.Value!.AfterFailures.Select(f => f.Command).ShouldBe(["pack-local"]);
        (await store.Get("S-1", Ct))!.State.ShouldBe("done");
        File.ReadAllText(Path.Combine(Repo, "story.txt")).ShouldBe("work");
        Directory.Exists(Worktree).ShouldBeFalse("earlier after steps still ran");
        Git(Repo, "branch", "--list", "task/S-1").ShouldBeEmpty();
    }
}
