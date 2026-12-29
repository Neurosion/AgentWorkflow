using System.Diagnostics;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// The dev task claim of samples/agentworkflow.workflow.yaml on a real git repo with samples/commands.yaml: it opens agents/worktrees/<id> on task/<id>
// cut from `main`, reuses an existing branch or worktree, and refuses (nothing written) when the worktree cannot be opened.
public sealed class ClaimWorktreeFlowTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static string Step(string baseValue) =>
        "{command: prepare-task-worktree, with: {base: " + baseValue + ", story: \"agents/worktrees/{item.parent}\"}}";

    private sealed class TickClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "aw-claimwt-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        // Git marks object files read-only on Windows.
        foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private static string SamplesDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "samples", "features"))) return Path.Combine(d.FullName, "samples");
        throw new DirectoryNotFoundException("samples not found above the test binary");
    }

    private static string Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.ShouldBe(0, error);
        return output.Replace("\r", "").Trim();
    }

    private static void Commit(string dir, string file, string? text = null)
    {
        var full = Path.Combine(dir, file);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text ?? file);
        Git(dir, "add", "-A");
        Git(dir, "commit", "-q", "-m", file);
    }

    private string Repo => Path.Combine(_root, "repo");

    private string Worktree => Path.Combine(Repo, "agents", "worktrees", "T-1");

    private string Heads() => Git(Repo, "for-each-ref", "--format=%(refname)", "refs/heads");

    private void InitRepo()
    {
        Directory.CreateDirectory(Repo);
        Git(Repo, "init", "-q", "-b", "main");
        Commit(Repo, "README.md");
    }

    private sealed record Rig(Dispatcher Claims, PlanningEngine Engine, InMemoryStateStore Store, TickClock Clock)
    {
        public Task<Outcome<ClaimOutcome>> Claim(bool named = true) => Claims.ClaimNext(new ClaimRequest("dev", "dev", "backlog", "submit", named ? "T-1" : null, D(("trigger", "claim"))), Ct);

        public async Task Claimed()
        {
            var r = await Claim();
            r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");
        }

        public Task<Outcome<FireResult>> Submit() =>
            Engine.Fire(new Event("submit", "T-1", "dev", D(("trigger", "submitted"), ("actor", "dev"), ("output", D()))), Ct);

        public async Task<ItemSnapshot> Item() => (await Store.Get("T-1", Ct))!;
    }

    // Story S-1 in progress, task T-1 (scope src/**) in backlog, on the shipped workflow with `edit` applied to its text.
    private Rig Build(Func<string, string>? edit = null, string workflow = "agentworkflow.workflow.yaml")
    {
        var clock = new TickClock();
        var samples = SamplesDir();
        var catalog = SampleRepo.Catalog(new HostLayout(Repo), SampleRepo.PassingChecks);
        var loaded = new ProductYamlLoader(
            [catalog, new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
             new LeaseCommands(clock), new ActivityCriteriaCommands(clock), new LinkCommands(), new ScopeCommands(),
             new HierarchyCommands(), new GateCommands()],
            schemaRoot: samples).LoadCombined((edit ?? (t => t))(File.ReadAllText(Path.Combine(samples, workflow))));
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var def = loaded.Value!;
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("S-1", "in-progress", D((HierarchyFields.Type, "story")), 0));
        store.Seed(new ItemSnapshot("T-1", "backlog",
            D((HierarchyFields.Type, "task"), (HierarchyFields.Parent, "S-1"), ("scope", new List<object?> { "src/**" })), 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(clock));
        return new Rig(new Dispatcher(engine, store), engine, store, clock);
    }

    // TC-W1
    [Fact]
    public async Task A_new_task_claim_opens_the_worktree_on_the_task_branch_at_the_tip_of_main()
    {
        InitRepo();
        var rig = Build();

        await rig.Claimed();

        Git(Worktree, "rev-parse", "--abbrev-ref", "HEAD").ShouldBe("task/T-1");
        Git(Worktree, "rev-parse", "HEAD").ShouldBe(Git(Repo, "rev-parse", "refs/heads/main"));
        ((await rig.Item()).Fields[LeaseFields.ClaimedBy]).ShouldBe("dev");
    }

    // TC-W2
    [Fact]
    public async Task The_worktree_is_cut_from_main_not_from_the_branch_the_repo_checkout_is_on()
    {
        InitRepo();
        Git(Repo, "branch", "other");
        Commit(Repo, "main-only.txt");
        Git(Repo, "checkout", "-q", "other");
        Commit(Repo, "other-only.txt");
        var rig = Build();

        await rig.Claimed();

        Git(Worktree, "rev-parse", "HEAD").ShouldBe(Git(Repo, "rev-parse", "refs/heads/main"));
        File.Exists(Path.Combine(Worktree, "main-only.txt")).ShouldBeTrue();
        File.Exists(Path.Combine(Worktree, "other-only.txt")).ShouldBeFalse();
    }

    // TC-W3
    [Fact]
    public async Task A_claim_step_without_a_base_fails_with_invalid_input_and_writes_nothing()
    {
        InitRepo();
        var rig = Build(t => t.Replace(Step("main"), "prepare-task-worktree"));
        var before = await rig.Item();

        var r = await rig.Claim();

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("invalid-input");
        r.Violation.Message.ShouldContain("Missing input 'base' for 'prepare-task-worktree'.");
        Heads().ShouldBe("refs/heads/main");
        Directory.Exists(Worktree).ShouldBeFalse();
        (await rig.Item()).ShouldBe(before);
    }

    // TC-W4
    [Theory]
    [InlineData("-x")]
    [InlineData("main;rm")]
    public async Task A_base_that_does_not_match_the_input_pattern_is_refused_before_git_runs(string badBase)
    {
        InitRepo();
        var rig = Build(t => t.Replace(Step("main"), Step('"' + badBase + '"')));

        var r = await rig.Claim();

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("invalid-input");
        Heads().ShouldBe("refs/heads/main");
        Directory.Exists(Worktree).ShouldBeFalse();
        (await rig.Item()).Fields.ShouldNotContainKey(LeaseFields.ClaimedBy);
    }

    // TC-W5
    [Fact]
    public async Task A_reclaim_reuses_the_worktree_and_keeps_commits_edits_and_untracked_files()
    {
        InitRepo();
        var rig = Build();
        await rig.Claimed();
        Commit(Worktree, "src/a.cs");
        File.WriteAllText(Path.Combine(Worktree, "src", "a.cs"), "edited");
        File.WriteAllText(Path.Combine(Worktree, "untracked.txt"), "u");
        var head = Git(Worktree, "rev-parse", "HEAD");
        var status = Git(Worktree, "status", "--porcelain");
        var heads = Heads();
        var expires = (await rig.Item()).Fields[LeaseFields.Expires];
        rig.Clock.UtcNow += TimeSpan.FromMinutes(5);

        await rig.Claimed();

        Git(Worktree, "rev-parse", "HEAD").ShouldBe(head);
        Git(Worktree, "status", "--porcelain").ShouldBe(status);
        Heads().ShouldBe(heads);
        (await rig.Item()).Fields[LeaseFields.Expires].ShouldNotBe(expires);
    }

    // TC-W6
    [Fact]
    public async Task A_worktree_directory_deleted_by_hand_is_reopened_on_the_same_branch_with_its_commits()
    {
        InitRepo();
        var rig = Build();
        await rig.Claimed();
        Commit(Worktree, "src/a.cs");
        var head = Git(Worktree, "rev-parse", "HEAD");
        var heads = Heads();
        foreach (var f in Directory.EnumerateFiles(Worktree, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(Worktree, recursive: true);

        await rig.Claimed();

        Git(Worktree, "rev-parse", "--abbrev-ref", "HEAD").ShouldBe("task/T-1");
        Git(Worktree, "rev-parse", "HEAD").ShouldBe(head);
        Heads().ShouldBe(heads);
    }

    // TC-W7
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_removed_worktree_is_reattached_to_its_branch_whether_the_ref_is_loose_or_packed(bool pack)
    {
        InitRepo();
        var rig = Build();
        await rig.Claimed();
        Commit(Worktree, "src/a.cs");
        var head = Git(Worktree, "rev-parse", "HEAD");
        Git(Repo, "worktree", "remove", Worktree);
        if (pack) Git(Repo, "pack-refs", "--all");
        File.Exists(Path.Combine(Repo, ".git", "refs", "heads", "task", "T-1")).ShouldBe(!pack);

        await rig.Claimed();

        Git(Worktree, "rev-parse", "--abbrev-ref", "HEAD").ShouldBe("task/T-1");
        Git(Worktree, "rev-parse", "HEAD").ShouldBe(head);
    }

    // TC-W8
    [Fact]
    public async Task The_submit_scope_check_still_judges_main_to_head_after_the_repo_checkout_moves()
    {
        InitRepo();
        Git(Repo, "branch", "other");
        var rig = Build();
        await rig.Claimed();
        Commit(Worktree, "src/a.cs");
        Git(Repo, "checkout", "-q", "other");
        Commit(Repo, "elsewhere/o.txt");
        await rig.Claimed();

        var r = await rig.Submit();

        r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");
        (await rig.Item()).State.ShouldBe("in-review");
    }

    // TC-W9
    [Fact]
    public async Task A_main_merged_into_the_task_branch_is_not_counted_by_the_submit_scope_check()
    {
        InitRepo();
        var rig = Build();
        await rig.Claimed();
        Commit(Worktree, "src/a.cs");
        Commit(Repo, "elsewhere/m.txt");
        Git(Worktree, "merge", "-q", "--no-edit", "main");

        var r = await rig.Submit();

        r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");
    }

    // TC-W10
    [Fact]
    public async Task A_claim_whose_base_branch_is_missing_is_refused_naming_the_command_and_writes_nothing()
    {
        InitRepo();
        var rig = Build(t => t.Replace(Step("main"), Step("nope")));
        var before = await rig.Item();

        var named = await rig.Claim();
        var unnamed = await rig.Claim(named: false);

        named.Violation!.Code.ShouldBe("before-failed");
        named.Violation.Message.ShouldContain("T-1");
        unnamed.Violation!.Code.ShouldBe("no-ready-task");
        unnamed.Violation.Message.ShouldContain("prepare-task-worktree");
        Heads().ShouldBe("refs/heads/main");
        Directory.Exists(Worktree).ShouldBeFalse();
        (await rig.Item()).ShouldBe(before);
    }

    // TC-W11
    [Fact]
    public async Task A_claim_refused_for_a_missing_base_succeeds_once_the_base_is_fixed()
    {
        InitRepo();
        var broken = Build(t => t.Replace(Step("main"), Step("nope")));
        (await broken.Claim()).IsOk.ShouldBeFalse();

        var fixedRig = Build();
        await fixedRig.Claimed();

        Git(Worktree, "rev-parse", "HEAD").ShouldBe(Git(Repo, "rev-parse", "refs/heads/main"));
    }

    // TC-W12
    [Fact]
    public async Task A_renewal_whose_worktree_cannot_be_reopened_is_refused_and_keeps_the_lease_and_the_branch()
    {
        InitRepo();
        var rig = Build();
        await rig.Claimed();
        Commit(Worktree, "src/a.cs");
        var head = Git(Worktree, "rev-parse", "HEAD");
        var expires = (await rig.Item()).Fields[LeaseFields.Expires];
        Git(Repo, "worktree", "remove", Worktree);
        Directory.CreateDirectory(Worktree);
        File.WriteAllText(Path.Combine(Worktree, "squatter.txt"), "x");
        rig.Clock.UtcNow += TimeSpan.FromMinutes(5);

        var r = await rig.Claim();

        r.Violation!.Code.ShouldBe("before-failed");
        r.Violation.Message.ShouldContain("T-1");
        var item = await rig.Item();
        item.Fields[LeaseFields.Expires].ShouldBe(expires);
        item.Fields[LeaseFields.ClaimedBy].ShouldBe("dev");
        Git(Repo, "rev-parse", "refs/heads/task/T-1").ShouldBe(head);
    }

    // TC-W13
    [Fact]
    public void The_shipped_catalog_probes_the_task_branch_loose_or_packed()
    {
        InitRepo();
        var spec = SampleRepo.Catalog(new HostLayout(Repo))
            .Specs().Single(s => s.Name == "branch-exists");
        Outcome<CommandResult> Probe() =>
            spec.Run(new CommandContext(new ItemSnapshot("T-1", "backlog", new Dictionary<string, object?>(), 0), "dev", new Dictionary<string, object?>(), new NoWrites()), Ct).GetAwaiter().GetResult();

        Probe().Violation!.Code.ShouldBe("command-failed");
        Git(Repo, "branch", "task/T-1");
        Probe().IsOk.ShouldBeTrue();
        Git(Repo, "pack-refs", "--all");
        File.Exists(Path.Combine(Repo, ".git", "refs", "heads", "task", "T-1")).ShouldBeFalse();
        Probe().IsOk.ShouldBeTrue();
        spec.SideEffects.ShouldBeFalse();
    }

    private sealed class NoWrites : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }

    private static string FindUp(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(relative);
    }

    // TC-W14
    [Fact]
    public void The_dev_guides_say_the_claim_opens_the_worktree_and_never_tell_a_dev_to_add_it_by_hand()
    {
        var guide = File.ReadAllText(FindUp("docs/agents/shell-and-scope.md"));
        var copy = File.ReadAllText(FindUp("samples/claude-code/plugin/docs/agents/shell-and-scope.md"));
        var dev = File.ReadAllText(FindUp(".agents/dev.md"));
        var repo = File.ReadAllText(FindUp(".agents/repo-workflow.md"));

        copy.ShouldBe(guide);
        guide.ShouldContain("never create the worktree by hand");
        repo.ShouldContain("The task claim opens it");
        dev.ShouldContain("The task claim opens its worktree");
        guide.ShouldNotContain("git -C <repo> worktree add");
        dev.ShouldNotContain("worktree add");
    }

    public static TheoryData<string> WorkflowSamples => new(
        "agentworkflow.workflow.yaml", "agentworkflow.dogfood.workflow.yaml", "agentworkflow-build.workflow.yaml", "pr-flow.workflow.yaml",
        "features/18-commands.workflow.yaml", "features/20-pull-request.workflow.yaml", "features/21-capstone.workflow.yaml");

    // TC-W15
    [Theory]
    [MemberData(nameof(WorkflowSamples))]
    public void Every_sample_step_that_opens_a_worktree_names_main_as_the_base(string name)
    {
        var steps = File.ReadAllLines(Path.Combine(SamplesDir(), name))
            .Where(l => !l.TrimStart().StartsWith('#')
                && (l.Contains("open-worktree", StringComparison.Ordinal) || l.Contains("prepare-task-worktree", StringComparison.Ordinal))).ToList();

        steps.Count.ShouldBeGreaterThanOrEqualTo(1);
        steps.ShouldAllBe(l => l.Contains("{command: open-worktree, with: {base: main}}", StringComparison.Ordinal)
            || l.Contains(Step("main"), StringComparison.Ordinal));
    }
}
