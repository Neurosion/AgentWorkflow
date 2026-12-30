using System.Diagnostics;
using System.Globalization;
using AgentWorkflow.Core.Planning;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// The automatic task merge on the shipped workflow and catalog over a real repository: claim, submit and review through the engine, with a stand-in
// for the suite. After every engine operation main, the remote and the main checkout are as before. Case ids are the story's test plan (F1-F26).
public sealed class TaskMergeFlowTests : IDisposable
{
    private const string Story = StoryMergeRepo.Story;
    private const string FailOne = "Write-Output 'failed Ns.First (3ms)'; Write-Output 'total: 3'; exit 2";
    private const string NoResults = "Write-Output 'Build FAILED.'; exit 1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private sealed class TickClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private readonly StoryMergeRepo _git = new();
    private readonly InMemoryStateStore _store = new();
    private readonly TickClock _clock = new();
    // Shared by every engine, as the processes of one server share their plan log.
    private readonly InMemoryPlanLog _log = new();
    private readonly Lazy<PlanningEngine> _engine;
    private Func<string, string> _catalogEdit = t => t;
    private string[] _main = [];

    public TaskMergeFlowTests()
    {
        ReviewCheckoutCleanupTests.CopyCleanupKit(_git.Repo);
        _engine = new(() => NewEngine());
        Rebaseline();
        SeedStory("S-1", "in-progress");
    }

    public void Dispose()
    {
        // A failed test can leave a suite of the engine waiting, which would hold the repository open.
        _git.Release();
        _git.Dispose();
    }

    private static string SamplesDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "samples", "features"))) return Path.Combine(d.FullName, "samples");
        throw new DirectoryNotFoundException("samples not found above the test binary");
    }

    // One engine per catalog: a catalog runs its side-effecting commands one at a time, so a second server process is a second engine.
    private PlanningEngine NewEngine(IPlanLog? log = null)
    {
        var samples = SamplesDir();
        var catalog = SampleRepo.Catalog(new HostLayout(_git.Repo),
            t => _catalogEdit(SampleRepo.PassingChecks(t).Replace(SampleRepo.PassingSuite, _git.SuiteCommand, StringComparison.Ordinal)));
        var loaded = new ProductYamlLoader(
            [catalog, new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(_clock), new EffectCommands(_clock),
             new LeaseCommands(_clock), new ActivityCriteriaCommands(_clock), new LinkCommands(), new ScopeCommands(),
             new HierarchyCommands(), new GateCommands()],
            schemaRoot: samples).LoadCombined(File.ReadAllText(Path.Combine(samples, "agentworkflow.workflow.yaml")));
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var def = loaded.Value!;
        return EngineRig.Create(_store, def.Registry, def.Actions, def.ToEngineOptions(_clock), log ?? _log);
    }

    private PlanningEngine Engine => _engine.Value;

    private static List<object?> Criteria() => [new Dictionary<string, object?> { ["id"] = "AC1", ["text"] = "works" }];

    private void SeedStory(string id, string state) =>
        _store.Seed(new ItemSnapshot(id, state, D((HierarchyFields.Type, "story"), ("criteria", Criteria())), 0));

    private void SeedTask(string id, string scope, string state = "backlog", string story = "S-1", params string[] deps)
    {
        var fields = D((HierarchyFields.Type, "task"), (HierarchyFields.Parent, story), ("scope", new List<object?> { scope }));
        if (deps.Length > 0) fields[Relations.Key] = new Dictionary<string, object?> { ["depends-on"] = deps.Cast<object?>().ToList() };
        _store.Seed(new ItemSnapshot(id, state, fields, 0));
    }

    private string[] MainState() =>
    [
        _git.Git("rev-parse", "refs/heads/main"),
        _git.Git("for-each-ref", "--format=%(refname) %(objectname)", "refs/remotes"),
        _git.Git("ls-remote", "origin"),
        _git.Git("rev-parse", "--abbrev-ref", "HEAD"),
        _git.Git("status", "--porcelain"),
    ];

    private void Rebaseline() => _main = MainState();

    private void MainUntouched() => MainState().ShouldBe(_main);

    // Uncommitted work in the main checkout, which no task step may read, move or depend on.
    private void Dirty(bool dirty)
    {
        if (!dirty) return;
        StoryMergeRepo.Write(_git.Repo, "y.cs", "dirty\n");
        StoryMergeRepo.Write(_git.Repo, "dirty.txt", "dirty\n");
        Rebaseline();
    }

    private async Task<ItemSnapshot> Item(string id) => (await _store.Get(id, Ct))!;

    private async Task<string> StateOf(string id) => (await Item(id)).State;

    private async Task<object?> Holder(string id) => (await Item(id)).Fields.GetValueOrDefault(LeaseFields.ClaimedBy);

    private Task<Outcome<ClaimOutcome>> TryClaim(
        string? id, string role = "dev", string actor = "dev", string state = "backlog", PlanningEngine? engine = null) =>
        new Dispatcher(engine ?? Engine, _store).ClaimNext(new ClaimRequest(role, actor, state, "submit", id, D(("trigger", "claim"))), Ct);

    private async Task Claim(string id, string role = "dev", string state = "backlog")
    {
        var r = await TryClaim(id, role, role, state);
        r.IsOk.ShouldBeTrue($"claim {id}: {r.Violation?.Code}: {r.Violation?.Message}");
        MainUntouched();
    }

    // The reason of a claim that is refused.
    private async Task<string> ClaimRefused(string id)
    {
        var r = await TryClaim(id);
        r.IsOk.ShouldBeFalse();
        MainUntouched();
        return r.Violation!.Message;
    }

    private Task<Outcome<FireResult>> Fire(
        string id, string trigger, string role = "dev", Dictionary<string, object?>? output = null, PlanningEngine? engine = null,
        CancellationToken? cancel = null) =>
        (engine ?? Engine).Fire(new Event("submit", id, role, D(("trigger", trigger), ("actor", role), ("output", output ?? D()))), cancel ?? Ct);

    private async Task<FireResult> Ok(string id, string trigger, string role = "dev", Dictionary<string, object?>? output = null)
    {
        var r = await Fire(id, trigger, role, output);
        r.IsOk.ShouldBeTrue($"{trigger} {id}: {r.Violation?.Code}: {r.Violation?.Message}");
        MainUntouched();
        return r.Value!;
    }

    private static Dictionary<string, object?> Clean(params string[] met) =>
        D(("outcome", "clean"), ("findings", new List<object?>()), ("met", met.Cast<object?>().ToList()), ("unmet", new List<object?>()));

    private static Dictionary<string, object?> WithFindings() =>
        D(("outcome", "findings"), ("findings", new List<object?> { D(("title", "t"), ("text", "x")) }),
          ("met", new List<object?>()), ("unmet", new List<object?>()));

    private async Task<FireResult> Approve(string id)
    {
        await Claim(id, "code-reviewer", "in-review");
        return await Ok(id, "approved", "code-reviewer", Clean());
    }

    // Approves as a caller of the engine must: one attempt can lose to another writer of the same story, so a refused approval is
    // fired again, and a merge report that lost is redone with `merge-retried`. Anything but a lost race is returned at once.
    private async Task<Outcome<FireResult>> ApproveRetryingLostRaces(string id, PlanningEngine engine)
    {
        const int retries = 5;
        var trigger = "approved";
        var role = "code-reviewer";
        var output = Clean();
        var wait = TimeSpan.FromMilliseconds(10);
        var result = await Fire(id, trigger, role, output, engine);
        for (var retry = 0; retry < retries; retry++, wait *= 2)
        {
            if (result.IsOk)
            {
                var failures = result.Value!.AfterFailures;
                if (failures.Count == 0 || !failures.All(f => PlanCodes.IsLostRace(f.Violation))) break;
                (trigger, role, output) = ("merge-retried", "dev", D());
            }
            else if (!PlanCodes.IsLostRace(result.Violation!)) break;

            await Task.Delay(wait, Ct);
            result = await Fire(id, trigger, role, output, engine);
        }

        return result;
    }

    private string Wt(string id) => _git.WorktreeOf(id);

    private string In(string id, params string[] args) => StoryMergeRepo.GitIn(Wt(id), args);

    private void Edit(string id, params (string Path, string Content)[] files)
    {
        foreach (var (path, content) in files) StoryMergeRepo.Write(Wt(id), path, content);
    }

    private void Work(string id, params (string Path, string Content)[] files)
    {
        Edit(id, files);
        In(id, "add", "-A");
        In(id, "commit", "-q", "-m", "work on " + id);
    }

    // A git command that is expected to end with a conflict.
    private static void Conflicts(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        process.ExitCode.ShouldBe(1, error.Result + output.Result);
    }

    private async Task ClaimAndWork(string id, params (string Path, string Content)[] files)
    {
        await Claim(id);
        Work(id, files);
    }

    // Claim, commit, submit and a clean review.
    private async Task<FireResult> Deliver(string id, params (string Path, string Content)[] files)
    {
        await ClaimAndWork(id, files);
        await Ok(id, "submitted");
        return await Approve(id);
    }

    // The same task, whose suite on the merged tree fails once.
    private async Task RefusedOnce(string id)
    {
        _git.Suite(FailOne);
        await Approve(id);
        (await StateOf(id)).ShouldBe("backlog");
        _git.Suite(StoryMergeRepo.Pass);
    }

    private async Task<string> RefusalText(string id) =>
        (await Item(id)).Read<Activities>().Value!.Items.Last(a => a.Findings is { Count: > 0 }).Findings![0].Text;

    private bool Holds(string id, string branchOrCommit) => _git.Contains("task/" + id, branchOrCommit);

    private async Task<DateTimeOffset> LeaseExpiry(string id) =>
        DateTimeOffset.Parse((string)(await Item(id)).Fields[LeaseFields.Expires]!, CultureInfo.InvariantCulture);

    private async Task UntilSuiteRuns(int runs)
    {
        var limit = Stopwatch.StartNew();
        while (_git.SuiteRuns.Count < runs)
        {
            limit.Elapsed.ShouldBeLessThan(TimeSpan.FromMinutes(2));
            await Task.Delay(50, Ct);
        }
    }

    // F1, F7
    private async Task ApprovalMergesTheTask(bool dirty)
    {
        SeedTask("S-1.a", "a.cs");
        await ClaimAndWork("S-1.a", ("a.cs", "a\n"));
        await Ok("S-1.a", "submitted");
        var checkout = Path.Combine(_git.WorktreeRoot, "rv-S-1.a");
        _git.Git("worktree", "add", "-q", "--detach", checkout, "task/S-1.a");
        _git.Tip(Story).ShouldBeNull();
        Dirty(dirty);

        var result = await Approve("S-1.a");

        result.AfterFailures.ShouldBeEmpty();
        var item = await Item("S-1.a");
        item.State.ShouldBe("done");
        var merge = item.Fields["merge-commit"].ShouldBeOfType<string>();
        merge.ShouldBe(_git.Tip(Story));
        item.Read<TransitionLog>().Value!.Entries
            .SelectMany(e => e.Changes?.Where(c => c.Key == "merge-commit").Select(c => c.Value.Value) ?? [])
            .ShouldHaveSingleItem().ShouldBe(merge);
        (await Holder("S-1.a")).ShouldBeNull();
        Directory.Exists(checkout).ShouldBeFalse();
        _git.Tip("task/S-1").ShouldBeNull();
    }

    [Fact]
    public Task F1_an_approved_task_is_merged_into_a_new_story_branch() => ApprovalMergesTheTask(dirty: false);

    // F2
    private async Task ARefusedApprovalGoesBack(string row, bool dirty)
    {
        SeedTask("S-1.a", "x.cs");
        await ClaimAndWork("S-1.a", ("x.cs", "task\n"));
        await Ok("S-1.a", "submitted");
        _git.Branch(Story);
        if (row == "conflict") _git.Commit(Story, ("x.cs", "story\n"));
        if (row == "failing") _git.Suite(FailOne);
        if (row == "no-results") _git.Suite(NoResults);
        var story = _git.Tip(Story);
        var task = _git.Tip("task/S-1.a");
        Dirty(dirty);

        await Approve("S-1.a");

        (await StateOf("S-1.a")).ShouldBe("backlog");
        (await Holder("S-1.a")).ShouldBeNull();
        (await RefusalText("S-1.a")).ShouldContain(row switch { "conflict" => "x.cs", "failing" => "Ns.First", _ => "no test results" });
        _git.Tip(Story).ShouldBe(story);
        _git.Tip("task/S-1.a").ShouldBe(task);
    }

    [Theory]
    [InlineData("conflict")]
    [InlineData("failing")]
    [InlineData("no-results")]
    public Task F2_a_refused_merge_sends_the_approved_task_back(string row) => ARefusedApprovalGoesBack(row, dirty: false);

    // F3
    private async Task ADocsOnlySubmitIsMergedAtOnce(string row, bool dirty)
    {
        SeedTask("S-1.a", "docs/own/**/*.md");
        await ClaimAndWork("S-1.a", ("docs/own/a.md", "task\n"));
        _git.Branch(Story);
        if (row == "conflict") _git.Commit(Story, ("docs/own/a.md", "story\n"));
        if (row == "failing") _git.Suite(FailOne);
        if (row == "no-results") _git.Suite(NoResults);
        var story = _git.Tip(Story);
        Dirty(dirty);

        await Ok("S-1.a", "submitted-light");

        (await StateOf("S-1.a")).ShouldBe(row == "clean" ? "done" : "backlog");
        (await Holder("S-1.a")).ShouldBeNull();
        _git.SuiteRuns.Count.ShouldBe(row == "conflict" ? 0 : 1);
        if (row == "clean") (await Item("S-1.a")).Fields["merge-commit"].ShouldBe(_git.Tip(Story));
        else _git.Tip(Story).ShouldBe(story);
    }

    [Theory]
    [InlineData("clean")]
    [InlineData("conflict")]
    [InlineData("failing")]
    [InlineData("no-results")]
    public Task F3_a_docs_only_submit_merges_without_a_review(string row) => ADocsOnlySubmitIsMergedAtOnce(row, dirty: false);

    [Theory]
    [InlineData("uncommitted", "submitted")]
    [InlineData("uncommitted", "submitted-light")]
    [InlineData("merging", "submitted")]
    [InlineData("merging", "submitted-light")]
    public async Task F4_a_worktree_with_unfinished_work_cannot_be_submitted(string row, string trigger)
    {
        var file = trigger == "submitted" ? "a.cs" : "docs/own/a.md";
        SeedTask("S-1.a", trigger == "submitted" ? "a.cs" : "docs/own/**/*.md");
        await ClaimAndWork("S-1.a", (file, "task\n"));
        if (row == "uncommitted") Edit("S-1.a", (file, "more\n"));
        else
        {
            _git.Branch("side");
            _git.Commit("side", (file, "side\n"));
            Conflicts(Wt("S-1.a"), "merge", "side");
        }

        var r = await Fire("S-1.a", trigger);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("uncommitted");
        (await StateOf("S-1.a")).ShouldBe("backlog");
        _git.SuiteRuns.ShouldBeEmpty();
        _git.Tip(Story).ShouldBeNull();
        MainUntouched();
    }

    [Theory]
    [InlineData("submitted", "a.cs", "a.cs")]
    [InlineData("submitted-light", "docs/own/**/*.md", "docs/own/a.md")]
    public async Task A_commit_on_a_detached_head_cannot_be_submitted(string trigger, string scope, string file)
    {
        SeedTask("S-1.a", scope);
        await Claim("S-1.a");
        In("S-1.a", "checkout", "-q", "--detach");
        Work("S-1.a", (file, "task\n"));

        var r = await Fire("S-1.a", trigger);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("tree-matches");
        (await StateOf("S-1.a")).ShouldBe("backlog");
        _git.SuiteRuns.ShouldBeEmpty();
        _git.Tip(Story).ShouldBeNull();
        MainUntouched();
    }

    [Fact]
    public async Task F5_the_next_task_starts_from_the_merged_dependencies()
    {
        SeedTask("S-1.a", "a.cs");
        SeedTask("S-1.b", "b.cs");
        SeedTask("S-1.c", "c.cs", deps: ["S-1.a", "S-1.b"]);
        await Deliver("S-1.a", ("a.cs", "a\n"));
        await Deliver("S-1.b", ("b.cs", "b\n"));

        await Claim("S-1.c");

        File.Exists(Path.Combine(Wt("S-1.c"), "a.cs")).ShouldBeTrue();
        File.Exists(Path.Combine(Wt("S-1.c"), "b.cs")).ShouldBeTrue();
    }

    [Theory]
    [InlineData("backlog")]
    [InlineData("in-review")]
    [InlineData("awaiting-decision")]
    [InlineData("merging")]
    public async Task F6_a_dependency_that_is_not_done_refuses_the_claim_before_any_command(string state)
    {
        _git.Branch(Story);
        var story = _git.Tip(Story);
        _git.Task("S-1.a", ("a.cs", "a\n"));
        SeedTask("S-1.a", "a.cs", state);
        SeedTask("S-1.c", "c.cs", deps: ["S-1.a"]);

        (await ClaimRefused("S-1.c")).ShouldContain("S-1.a");

        _git.Tip("task/S-1.c").ShouldBeNull();
        Directory.Exists(Wt("S-1.c")).ShouldBeFalse();
        _git.Tip(Story).ShouldBe(story);
        _git.SuiteRuns.ShouldBeEmpty();
    }

    // Two tasks of one story with their reviews claimed, so both can be approved.
    private async Task TwoTasksInReview()
    {
        SeedTask("S-1.a", "a.cs");
        SeedTask("S-1.b", "b.cs");
        foreach (var (id, file) in new[] { ("S-1.a", "a.cs"), ("S-1.b", "b.cs") })
        {
            await ClaimAndWork(id, (file, id + "\n"));
            await Ok(id, "submitted");
            await Claim(id, "code-reviewer", "in-review");
        }
    }

    private async Task BothTasksLanded()
    {
        var commits = new List<object?>();
        foreach (var id in new[] { "S-1.a", "S-1.b" })
        {
            var item = await Item(id);
            item.State.ShouldBe("done");
            commits.Add(item.Fields["merge-commit"]);
            _git.Contains(Story, _git.Tip("task/" + id)!).ShouldBeTrue();
        }

        commits.Distinct().Count().ShouldBe(2);
        MainUntouched();
    }

    [Fact]
    public async Task F8_two_approvals_at_once_both_land()
    {
        await TwoTasksInReview();
        var second = NewEngine();

        var results = await Task.WhenAll(
            Task.Run(() => ApproveRetryingLostRaces("S-1.a", Engine), Ct),
            Task.Run(() => ApproveRetryingLostRaces("S-1.b", second), Ct));

        results.ShouldAllBe(r => r.IsOk && r.Value!.AfterFailures.Count == 0);
        await BothTasksLanded();
    }

    // Runs `rival` after the engine has planned its `run`th run and before that run commits: the executor asks the log for the
    // applied steps before it checks that the items it read are unchanged.
    private sealed class RivalPlanLog(IPlanLog inner, int run, Func<Task> rival) : IPlanLog
    {
        private int _runs;

        public async Task<Outcome<IReadOnlyList<LogApplied>>> AppliedSoFar(string planId, CancellationToken ct = default)
        {
            if (++_runs == run) await rival();
            return await inner.AppliedSoFar(planId, ct);
        }

        public Task<Outcome<bool>> Begin(string planId, IPlanSteps steps, IUndoable undo, IHasEffects effects, CancellationToken ct = default) =>
            inner.Begin(planId, steps, undo, effects, ct);

        public Task<Outcome<bool>> Applied(string planId, LogApplied entry, CancellationToken ct = default) => inner.Applied(planId, entry, ct);

        public Task<Outcome<bool>> Close(string planId, LogStatus status, CancellationToken ct = default) => inner.Close(planId, status, ct);

        public Task<Outcome<IReadOnlyList<string>>> OpenPlanIds(CancellationToken ct = default) => inner.OpenPlanIds(ct);

        public Task<Outcome<PlanLogRecord?>> Read(string planId, CancellationToken ct = default) => inner.Read(planId, ct);
    }

    // The engine of the second approval, whose `run`th run loses to the approval of the first task. Run 1 is the approval, run 2 the
    // report of its merge.
    private PlanningEngine EngineLosingToTheOtherApproval(int run) =>
        NewEngine(new RivalPlanLog(_log, run, async () => (await Fire("S-1.a", "approved", "code-reviewer", Clean())).IsOk.ShouldBeTrue()));

    [Fact]
    public async Task F8_an_approval_that_loses_the_race_writes_nothing_and_succeeds_when_fired_again()
    {
        await TwoTasksInReview();
        var losing = EngineLosingToTheOtherApproval(1);
        var before = await Item("S-1.b");

        var lost = await Fire("S-1.b", "approved", "code-reviewer", Clean(), losing);

        lost.Violation!.Code.ShouldBe(PlanCodes.PlanStale);
        var after = await Item("S-1.b");
        after.State.ShouldBe("in-review");
        after.Token.ShouldBe(before.Token);
        _git.SuiteRuns.Count.ShouldBe(1);

        var again = await Fire("S-1.b", "approved", "code-reviewer", Clean(), losing);

        again.IsOk.ShouldBeTrue(again.Violation?.Message);
        again.Value!.AfterFailures.ShouldBeEmpty();
        await BothTasksLanded();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task F8_retrying_a_lost_race_lands_the_task(int run)
    {
        await TwoTasksInReview();

        var result = await ApproveRetryingLostRaces("S-1.b", EngineLosingToTheOtherApproval(run));

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        result.Value!.AfterFailures.ShouldBeEmpty();
        await BothTasksLanded();
    }

    // F9
    private async Task DoneTasksWithoutAMergeCommitAreBroughtIn(bool dirty)
    {
        var tips = new Dictionary<string, string>();
        foreach (var id in new[] { "S-1.a", "S-1.b", "S-1.d" })
        {
            tips[id] = _git.Task(id, (id + ".cs", id + "\n"));
            SeedTask(id, id + ".cs", "done");
        }

        SeedTask("S-1.c", "c.cs", deps: [.. tips.Keys]);
        Dirty(dirty);

        await Claim("S-1.c");

        foreach (var (id, tip) in tips)
        {
            _git.Contains(Story, tip).ShouldBeTrue();
            Holds("S-1.c", tip).ShouldBeTrue();
            (await StateOf(id)).ShouldBe("done");
        }
    }

    [Fact]
    public Task F9_a_claim_merges_done_dependencies_that_never_went_through_merging() => DoneTasksWithoutAMergeCommitAreBroughtIn(dirty: false);

    // F10
    private async Task OlderDependenciesThatFailSkipTheTask(string row, bool dirty)
    {
        _git.Branch(Story);
        if (row == "conflict") _git.Commit(Story, ("x.cs", "story\n"));
        _git.Task("S-1.a", ("x.cs", "task\n"));
        if (row == "failing") _git.Suite(FailOne);
        if (row == "no-results") _git.Suite(NoResults);
        SeedTask("S-1.a", "x.cs", "done");
        SeedTask("S-1.c", "c.cs", deps: ["S-1.a"]);
        SeedTask("S-1.z", "z.cs");
        var story = _git.Tip(Story);
        Dirty(dirty);

        var reason = await ClaimRefused("S-1.c");

        reason.ShouldContain("S-1.a");
        reason.ShouldContain(row switch { "conflict" => "x.cs", "failing" => "Ns.First", _ => "no test results" });
        (await Holder("S-1.c")).ShouldBeNull();
        Directory.Exists(Wt("S-1.c")).ShouldBeFalse();
        _git.Tip(Story).ShouldBe(story);

        var next = await TryClaim(null);

        next.IsOk.ShouldBeTrue(next.Violation?.Message);
        next.Value!.Item.Id.ShouldBe("S-1.z");
        next.Value!.Result.Warnings.ShouldNotBeNull().ShouldContain(w => w.StartsWith("claim-skipped") && w.Contains("S-1.c"));
        MainUntouched();
    }

    [Theory]
    [InlineData("conflict")]
    [InlineData("failing")]
    [InlineData("no-results")]
    public Task F10_older_dependencies_that_fail_refuse_the_claim_and_leave_the_next_task(string row) =>
        OlderDependenciesThatFailSkipTheTask(row, dirty: false);

    [Theory]
    [InlineData("first", "submitted")]
    [InlineData("first", "submitted-light")]
    [InlineData("reclaim", "submitted")]
    [InlineData("reclaim", "submitted-light")]
    public async Task F11_inherited_files_are_not_the_tasks_own_until_it_edits_them(string row, string trigger)
    {
        var light = trigger == "submitted-light";
        var own = light ? "docs/own/b.md" : "b.cs";
        var inherited = light ? "docs/other/a.md" : "a.cs";
        _git.Task("S-1.a", (inherited, "a\n"), ("more.cs", "more\n"));
        SeedTask("S-1.b", light ? "docs/own/**/*.md" : "b.cs");
        if (row == "first") _git.Merged("S-1.a");
        await ClaimAndWork("S-1.b", (own, "b\n"));
        if (row == "reclaim")
        {
            _git.Suite(FailOne);
            await Ok("S-1.b", trigger);
            if (!light) await Approve("S-1.b");
            (await StateOf("S-1.b")).ShouldBe("backlog");
            _git.Suite(StoryMergeRepo.Pass);
            _git.Merged("S-1.a");
            await Claim("S-1.b");
        }

        Work("S-1.b", (inherited, "edited\n"), (own, "again\n"));
        var r = await Fire("S-1.b", trigger);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("out-of-scope-files");
        r.Violation.Message.ShouldContain(inherited);
        r.Violation.Message.ShouldNotContain("more.cs");
        r.Violation.Message.ShouldEndWith($": {inherited}.");

        Work("S-1.b", (inherited, "a\n"));
        await Ok("S-1.b", trigger);
        (await StateOf("S-1.b")).ShouldBe(light ? "done" : "in-review");
    }

    [Fact]
    public async Task F12_a_dependency_of_another_story_waits_for_that_story_to_land()
    {
        SeedStory("S-2", "in-progress");
        _git.Task("S-2.x", ("s2.cs", "s2\n"));
        SeedTask("S-2.x", "s2.cs", "done", "S-2");
        SeedTask("S-1.c", "c.cs", deps: ["S-2.x"]);

        (await ClaimRefused("S-1.c")).ShouldContain("S-2.x");
        Directory.Exists(Wt("S-1.c")).ShouldBeFalse();

        _git.Git("merge", "-q", "--no-ff", "-m", "land S-2", "task/S-2.x");
        Rebaseline();
        await Claim("S-1.c");

        File.Exists(Path.Combine(Wt("S-1.c"), "s2.cs")).ShouldBeTrue();
    }

    // F13
    private async Task TheSecondOfTwoConflictingTasksResolvesAndLands(bool dirty)
    {
        SeedTask("S-1.a", "x.cs");
        SeedTask("S-1.b", "x.cs");
        await ClaimAndWork("S-1.a", ("x.cs", "a\n"));
        await ClaimAndWork("S-1.b", ("x.cs", "b\n"));
        await Ok("S-1.a", "submitted");
        await Ok("S-1.b", "submitted");
        Dirty(dirty);
        await Approve("S-1.a");

        await Approve("S-1.b");

        (await StateOf("S-1.b")).ShouldBe("backlog");
        await Claim("S-1.b");
        File.ReadAllText(Path.Combine(Wt("S-1.b"), "x.cs")).ShouldContain("<<<<<<<");
        Work("S-1.b", ("x.cs", "a\nb\n"));
        await Ok("S-1.b", "submitted");
        await Approve("S-1.b");

        (await StateOf("S-1.b")).ShouldBe("done");
        _git.Git("show", Story + ":x.cs").ReplaceLineEndings("\n").ShouldBe("a\nb");
    }

    [Fact]
    public Task F13_a_conflict_with_a_sibling_is_resolved_in_the_task_worktree() => TheSecondOfTwoConflictingTasksResolvesAndLands(dirty: false);

    [Fact]
    public async Task F14_a_conflict_with_main_is_resolved_before_the_story_branch_exists()
    {
        SeedTask("S-1.a", "x.cs");
        await ClaimAndWork("S-1.a", ("x.cs", "task\n"));
        await Ok("S-1.a", "submitted");
        _git.Commit("main", ("x.cs", "main\n"));
        Rebaseline();

        await Approve("S-1.a");

        (await StateOf("S-1.a")).ShouldBe("backlog");
        _git.Tip(Story).ShouldBeNull();
        await Claim("S-1.a");
        File.ReadAllText(Path.Combine(Wt("S-1.a"), "x.cs")).ShouldContain("<<<<<<<");
        Work("S-1.a", ("x.cs", "main\ntask\n"));
        await Ok("S-1.a", "submitted");
        await Approve("S-1.a");

        (await StateOf("S-1.a")).ShouldBe("done");
        _git.Contains(Story, _git.Tip("main")!).ShouldBeTrue();
    }

    [Theory]
    [InlineData("F1")]
    [InlineData("F2")]
    [InlineData("F3")]
    [InlineData("F9")]
    [InlineData("F10")]
    [InlineData("F13")]
    public Task F15_uncommitted_work_in_the_main_checkout_changes_nothing(string scenario) => scenario switch
    {
        "F1" => ApprovalMergesTheTask(dirty: true),
        "F2" => ARefusedApprovalGoesBack("conflict", dirty: true),
        "F3" => ADocsOnlySubmitIsMergedAtOnce("clean", dirty: true),
        "F9" => DoneTasksWithoutAMergeCommitAreBroughtIn(dirty: true),
        "F10" => OlderDependenciesThatFailSkipTheTask("failing", dirty: true),
        _ => TheSecondOfTwoConflictingTasksResolvesAndLands(dirty: true),
    };

    // Rows: a task left in merging with nothing merged, with the story branch already moved, or with a refusal recorded but not reported.
    [Theory]
    [InlineData("nothing", "dev")]
    [InlineData("nothing", "code-reviewer")]
    [InlineData("nothing", "human")]
    [InlineData("moved", "dev")]
    [InlineData("refusal", "dev")]
    public async Task F16_a_retry_finishes_a_task_left_in_merging(string row, string role)
    {
        _git.Task("S-1.a", ("a.cs", "a\n"));
        SeedTask("S-1.a", "a.cs", "merging");
        string? merged = null;
        if (row == "moved") merged = _git.Merged("S-1.a");
        if (row == "refusal")
        {
            _git.Suite(FailOne);
            _git.Merge("S-1.a").Exit.ShouldBe(0);
        }

        var runs = _git.SuiteRuns.Count;

        var result = await Ok("S-1.a", "merge-retried", role);

        result.AfterFailures.ShouldBeEmpty();
        var item = await Item("S-1.a");
        if (row == "refusal")
        {
            item.State.ShouldBe("backlog");
            (await RefusalText("S-1.a")).ShouldContain("Ns.First");
            _git.SuiteRuns.Count.ShouldBe(runs);
            return;
        }

        item.State.ShouldBe("done");
        item.Fields["merge-commit"].ShouldBe(_git.Tip(Story));
        if (row == "moved")
        {
            item.Fields["merge-commit"].ShouldBe(merged);
            _git.SuiteRuns.Count.ShouldBe(runs);
        }
    }

    // F16: the server or client gave up on the approval while the suite ran, so the plan stays open until an operator resumes it.
    [Theory]
    [InlineData(false, "dev")]
    [InlineData(false, "code-reviewer")]
    [InlineData(false, "human")]
    [InlineData(true, "dev")]
    public async Task F16_a_cancelled_approval_is_finished_by_a_retry_once_its_plan_is_resumed(bool suiteFails, string role)
    {
        SeedTask("S-1.a", "a.cs");
        await ClaimAndWork("S-1.a", ("a.cs", "a\n"));
        await Ok("S-1.a", "submitted");
        await Claim("S-1.a", "code-reviewer", "in-review");
        _git.SuiteBlocksFirstRun(suiteFails ? FailOne : StoryMergeRepo.Pass);
        using var call = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var approval = Task.Run(() => Fire("S-1.a", "approved", "code-reviewer", Clean(), cancel: call.Token), Ct);
        await UntilSuiteRuns(1);
        await call.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => approval);
        var restarted = NewEngine();
        var early = await Fire("S-1.a", "merge-retried", role, engine: restarted);

        early.Violation!.Code.ShouldBe("plan-pending");
        (await StateOf("S-1.a")).ShouldBe("merging");

        _git.Release();
        var resumed = await restarted.Resume(Ct);

        resumed.IsOk.ShouldBeTrue(resumed.Violation?.Message);
        (await StateOf("S-1.a")).ShouldBe("merging");
        var runs = _git.SuiteRuns.Count;

        (await Ok("S-1.a", "merge-retried", role)).AfterFailures.ShouldBeEmpty();

        _git.SuiteRuns.Count.ShouldBe(runs);
        if (suiteFails)
        {
            (await StateOf("S-1.a")).ShouldBe("backlog");
            (await RefusalText("S-1.a")).ShouldContain("Ns.First");
            return;
        }

        (await StateOf("S-1.a")).ShouldBe("done");
        (await Item("S-1.a")).Fields["merge-commit"].ShouldBe(_git.Tip(Story));
        MainUntouched();
    }

    // The merge lock of the story, as another merge holds it.
    private FileStream HoldLock()
    {
        Directory.CreateDirectory(_git.LockFolder);
        return new FileStream(Path.Combine(_git.LockFolder, "S-1.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private void ShortLockWait() =>
        _catalogEdit = t => t.Replace("-SuiteCommand, '", "-LockWaitSeconds, \"2\", -SuiteCommand, '", StringComparison.Ordinal);

    // F16, F18
    [Fact]
    public async Task A_merge_without_a_verdict_leaves_the_task_and_its_story_waiting_until_a_retry()
    {
        ShortLockWait();
        SeedTask("S-1.a", "a.cs");
        await ClaimAndWork("S-1.a", ("a.cs", "a\n"));
        await Ok("S-1.a", "submitted");

        FireResult result;
        using (HoldLock()) result = await Approve("S-1.a");

        result.AfterFailures.ShouldHaveSingleItem().Violation.Message.ShouldContain("lock");
        var item = await Item("S-1.a");
        item.State.ShouldBe("merging");
        item.Read<Activities>().Value!.Items.ShouldAllBe(a => a.Findings == null || a.Findings.Count == 0);
        (await StateOf("S-1")).ShouldBe("in-progress");

        (await Ok("S-1.a", "merge-retried")).AfterFailures.ShouldBeEmpty();

        (await StateOf("S-1.a")).ShouldBe("done");
        (await StateOf("S-1")).ShouldBe("in-review");
    }

    [Fact]
    public async Task F17_a_retry_during_the_merge_is_refused_and_the_merge_happens_once()
    {
        SeedTask("S-1.a", "a.cs");
        await ClaimAndWork("S-1.a", ("a.cs", "a\n"));
        await Ok("S-1.a", "submitted");
        await Claim("S-1.a", "code-reviewer", "in-review");
        _git.SuiteBlocksFirstRun();
        var second = NewEngine();

        var approval = Task.Run(() => Fire("S-1.a", "approved", "code-reviewer", Clean()), Ct);
        await UntilSuiteRuns(1);
        var retry = await Fire("S-1.a", "merge-retried", engine: second);
        _git.Release();
        var result = await approval;

        retry.Violation!.Code.ShouldBe("plan-pending");
        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        result.Value!.AfterFailures.ShouldBeEmpty();
        (await StateOf("S-1.a")).ShouldBe("done");
        (await Item("S-1.a")).Fields["merge-commit"].ShouldBe(_git.Tip(Story));
        _git.SuiteRuns.Count.ShouldBe(1);
        MainUntouched();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F18_the_story_moves_to_review_only_once_the_last_task_is_merged(bool refused)
    {
        SeedTask("S-1.a", "a.cs");
        await ClaimAndWork("S-1.a", ("a.cs", "a\n"));
        await Ok("S-1.a", "submitted");
        if (refused) _git.Suite(FailOne);

        await Approve("S-1.a");

        (await StateOf("S-1")).ShouldBe(refused ? "in-progress" : "in-review");
    }

    // One review round of a claimed task with its work committed: the reviewer sends it back, or approves and the merge is refused.
    private async Task Round(string id, string kind)
    {
        await Claim(id);
        await Ok(id, "submitted");
        if (kind == "refused")
        {
            await RefusedOnce(id);
            return;
        }

        await Claim(id, "code-reviewer", "in-review");
        await Ok(id, "changes-requested", "code-reviewer", WithFindings());
    }

    [Theory]
    [InlineData("sent-back,refused", "escalated")]
    [InlineData("sent-back,refused", "approved")]
    [InlineData("refused,sent-back", "escalated")]
    [InlineData("refused,refused", "approved")]
    [InlineData("sent-back,refused,refused", "escalated")]
    [InlineData("sent-back,refused,refused", "approved")]
    public async Task F19_refused_merges_count_as_review_rounds(string rounds, string exit)
    {
        SeedTask("S-1.a", "a.cs");
        await ClaimAndWork("S-1.a", ("a.cs", "a\n"));
        foreach (var kind in rounds.Split(',')) await Round("S-1.a", kind);
        await Claim("S-1.a");
        await Ok("S-1.a", "submitted");
        await Claim("S-1.a", "code-reviewer", "in-review");

        (await Fire("S-1.a", "changes-requested", "code-reviewer", WithFindings())).IsOk.ShouldBeFalse();

        if (exit == "escalated")
        {
            await Ok("S-1.a", "escalated", "code-reviewer", D(("items", new List<object?> { D(("type", "decision"), ("title", "t")) })));
            (await StateOf("S-1.a")).ShouldBe("awaiting-decision");
        }
        else
        {
            await Ok("S-1.a", "approved", "code-reviewer", Clean());
            (await StateOf("S-1.a")).ShouldBe("done");
        }
    }

    [Fact]
    public async Task F19_one_refused_merge_leaves_room_for_another_send_back()
    {
        SeedTask("S-1.a", "a.cs");
        await ClaimAndWork("S-1.a", ("a.cs", "a\n"));
        await Round("S-1.a", "refused");

        await Round("S-1.a", "sent-back");

        (await StateOf("S-1.a")).ShouldBe("backlog");
    }

    [Theory]
    [InlineData("merged", "dev")]
    [InlineData("merged", "code-reviewer")]
    [InlineData("merged", "human")]
    [InlineData("merge-refused", "dev")]
    [InlineData("merge-refused", "code-reviewer")]
    [InlineData("merge-refused", "human")]
    [InlineData("merge-retried", "architect")]
    [InlineData("merge-retried", "qa")]
    public async Task F20_only_the_server_reports_a_merge_and_only_a_few_roles_retry_it(string trigger, string role)
    {
        SeedTask("S-1.a", "a.cs", "merging");
        var output = trigger == "merged" ? D(("merge-commit", new string('a', 40))) : trigger == "merge-refused" ? D(("outcome", "findings"), ("findings", WithFindings()["findings"])) : D();

        var r = await Fire("S-1.a", trigger, role, output);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("role-denied");
        (await StateOf("S-1.a")).ShouldBe("merging");
    }

    [Theory]
    [InlineData("dev")]
    [InlineData("code-reviewer")]
    [InlineData("human")]
    [InlineData("architect")]
    [InlineData("system")]
    public async Task F20_a_task_in_merging_cannot_be_claimed(string role)
    {
        SeedTask("S-1.a", "a.cs", "merging");

        (await TryClaim("S-1.a", role, role, "merging")).IsOk.ShouldBeFalse();
    }

    [Theory]
    [InlineData("obsoleted")]
    [InlineData("cancelled")]
    public async Task F21_a_task_cannot_be_ended_during_its_merge(string row)
    {
        SeedTask("S-1.a", "a.cs");
        await ClaimAndWork("S-1.a", ("a.cs", "a\n"));
        await Ok("S-1.a", "submitted");
        await Claim("S-1.a", "code-reviewer", "in-review");
        _git.SuiteBlocksFirstRun();
        var second = NewEngine();

        var approval = Task.Run(() => Fire("S-1.a", "approved", "code-reviewer", Clean()), Ct);
        await UntilSuiteRuns(1);
        var ended = row == "obsoleted"
            ? await Fire("S-1.a", "obsoleted", "system", engine: second)
            : await Fire("S-1", "cancelled", "human", engine: second);
        _git.Release();
        var result = await approval;

        ended.Violation!.Code.ShouldBe("plan-pending");
        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        result.Value!.AfterFailures.ShouldBeEmpty();
        (await StateOf("S-1.a")).ShouldBe("done");
        _git.SuiteRuns.Count.ShouldBe(1);
        _git.Git("rev-list", "--count", "--merges", Story).ShouldBe("1");
        MainUntouched();
    }

    [Fact]
    public async Task F23_a_claim_that_ran_the_suite_for_longer_than_a_lease_still_holds_a_full_lease()
    {
        SeedTask("S-1.z", "z.cs");
        await Claim("S-1.z");
        var length = await LeaseExpiry("S-1.z") - _clock.UtcNow;
        _git.Task("S-1.a", ("a.cs", "a\n"));
        SeedTask("S-1.a", "a.cs", "done");
        SeedTask("S-1.c", "c.cs", deps: ["S-1.a"]);
        _git.SuiteBlocksFirstRun();

        var claim = Task.Run(() => TryClaim("S-1.c"), Ct);
        await UntilSuiteRuns(1);
        _clock.UtcNow += TimeSpan.FromMinutes(95);
        _git.Release();
        var r = await claim;

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (await LeaseExpiry("S-1.c")).ShouldBe(_clock.UtcNow + length);
    }

    [Fact]
    public async Task F23_two_claims_of_one_task_give_one_lease_and_one_merge()
    {
        _git.Task("S-1.a", ("a.cs", "a\n"));
        SeedTask("S-1.a", "a.cs", "done");
        SeedTask("S-1.c", "c.cs", deps: ["S-1.a"]);
        var second = NewEngine();

        var results = await Task.WhenAll(
            Task.Run(() => TryClaim("S-1.c", actor: "dev-1"), Ct),
            Task.Run(() => TryClaim("S-1.c", actor: "dev-2", engine: second), Ct));

        var winner = results.Where(r => r.IsOk).ShouldHaveSingleItem();
        (await Holder("S-1.c")).ShouldBe(results[0].IsOk ? "dev-1" : "dev-2");
        Directory.Exists(Wt("S-1.c")).ShouldBeTrue();
        _git.SuiteRuns.Count.ShouldBe(1);
        _git.Git("rev-list", "--count", "--merges", Story).ShouldBe("1");
        MainUntouched();
    }

    [Fact]
    public async Task F24_main_gets_the_story_only_when_it_is_landed()
    {
        var files = new[] { ("S-1.a", "a.cs"), ("S-1.b", "b.cs"), ("S-1.c", "c.cs") };
        foreach (var (id, file) in files) SeedTask(id, file);
        foreach (var (id, file) in files) await Deliver(id, (file, id + "\n"));
        (await StateOf("S-1")).ShouldBe("in-review");
        foreach (var (id, type) in new[] { ("S-1.cr", "code-review"), ("S-1.sr", "security-review") })
            _store.Seed(new ItemSnapshot(id, "passed", D((HierarchyFields.Type, type), (HierarchyFields.Parent, "S-1")), 0));

        await Ok("S-1", "approved", "human");
        await Claim("S-1", "dev", "merging");
        var main = _git.Tip("main");
        var r = await Fire("S-1", "landed");

        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        (await StateOf("S-1")).ShouldBe("done");
        _git.Tip("main").ShouldNotBe(main);
        foreach (var (_, file) in files) File.Exists(Path.Combine(_git.Repo, file)).ShouldBeTrue();
    }

    [Fact]
    public async Task F24_a_test_plan_is_approved_while_a_task_is_merging()
    {
        SeedStory("S-2", "plan-review");
        SeedTask("S-2.a", "a.cs", "merging", "S-2");
        foreach (var (id, type) in new[] { ("S-2.cr", "code-review"), ("S-2.sr", "security-review") })
            _store.Seed(new ItemSnapshot(id, "pending", D((HierarchyFields.Type, type), (HierarchyFields.Parent, "S-2")), 0));
        var claim = await TryClaim("S-2", "spec-reviewer", "spec-reviewer", "plan-review");
        claim.IsOk.ShouldBeTrue(claim.Violation?.Message);

        await Ok("S-2", "approved", "spec-reviewer", Clean("AC1"));

        (await StateOf("S-2")).ShouldBe("test-planned");
    }

    [Theory]
    [InlineData("submitted", true)]
    [InlineData("submitted", false)]
    [InlineData("submitted-light", true)]
    [InlineData("submitted-light", false)]
    public async Task F25_deleting_a_file_only_a_sibling_made_is_the_tasks_own_change(string trigger, bool inScope)
    {
        var light = trigger == "submitted-light";
        var sibling = light ? "docs/other/n.md" : "n.cs";
        var own = light ? "docs/own/b.md" : "b.cs";
        _git.Task("S-1.a", (sibling, "n\n"));
        SeedTask("S-1.a", sibling, "done");
        SeedTask("S-1.b", inScope ? (light ? "docs/**/*.md" : "*.cs") : (light ? "docs/own/**/*.md" : "b.cs"), deps: ["S-1.a"]);
        await ClaimAndWork("S-1.b", (own, "b\n"));
        In("S-1.b", "rm", "-q", sibling);
        In("S-1.b", "commit", "-q", "-m", "delete");

        var r = await Fire("S-1.b", trigger);

        if (inScope)
        {
            r.IsOk.ShouldBeTrue(r.Violation?.Message);
            (await StateOf("S-1.b")).ShouldBe(light ? "done" : "in-review");
        }
        else
        {
            r.IsOk.ShouldBeFalse();
            r.Violation!.Code.ShouldBe("out-of-scope-files");
            r.Violation.Message.ShouldContain(sibling);
        }
    }

    [Fact]
    public async Task F26_a_sibling_merged_by_hand_counts_as_own_until_a_claim_puts_it_on_the_story()
    {
        SeedTask("S-1.a", "a.cs", "done");
        SeedTask("S-1.c", "c.cs", deps: ["S-1.a"]);
        _git.Branch(Story);
        await ClaimAndWork("S-1.c", ("c.cs", "c\n"));
        _git.Task("S-1.a", ("a.cs", "a\n"));
        In("S-1.c", "merge", "-q", "--no-edit", "task/S-1.a");

        var r = await Fire("S-1.c", "submitted");

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("out-of-scope-files");
        r.Violation.Message.ShouldContain("a.cs");

        await Claim("S-1.c");
        _git.Contains(Story, _git.Tip("task/S-1.a")!).ShouldBeTrue();
        await Ok("S-1.c", "submitted");
        (await StateOf("S-1.c")).ShouldBe("in-review");
    }
}
