using Shouldly;
namespace AgentWorkflow.Core.Tests;

// samples/agentworkflow.workflow.yaml: a task-based story whose landing was refused goes from `merging` back to `defined` with fresh reviews.
public sealed class DogfoodSendBackTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private sealed class TickClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "aw-sendback-" + Guid.NewGuid().ToString("N"));
    private readonly InMemoryStateStore _store = new();
    private PlanningEngine _engine = null!;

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

    private static Dictionary<string, object?> Reviews(string suffix = "n") => D(("items", new List<object?>
    {
        D(("type", "code-review"), ("key", "cr" + suffix), ("title", "Code")),
        D(("type", "security-review"), ("key", "sr" + suffix), ("title", "Security")),
    }));

    // Story S-1 in `merging`, claimed by dev, with passed reviews and a worktree on its landing branch. A task-based story holds a done task.
    private async Task World(bool taskBased = true)
    {
        Directory.CreateDirectory(Repo);
        Git(Repo, "init", "-q", "-b", "main");
        Git(Repo, "config", "user.name", "t");
        Git(Repo, "config", "user.email", "t@example.com");
        Git(Repo, "config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(Repo, "README.md"), "readme");
        Git(Repo, "add", "-A");
        Git(Repo, "commit", "-q", "-m", "init");
        Git(Repo, "worktree", "add", "-q", "-b", "agents/worktrees/S-1", Worktree);

        var clock = new TickClock();
        var loaded = new ProductYamlLoader(
            [SampleRepo.Catalog(new HostLayout(Repo), text => text), new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock),
             new EffectCommands(clock), new LeaseCommands(clock), new ActivityCriteriaCommands(clock), new LinkCommands(), new ScopeCommands(),
             new HierarchyCommands(), new GateCommands()],
            schemaRoot: Samples()).LoadCombined(File.ReadAllText(Path.Combine(Samples(), "agentworkflow.workflow.yaml")));
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var def = loaded.Value!;
        _store.Seed(new ItemSnapshot("S-1", "merging",
            D((HierarchyFields.Type, "story"), ("criteria", new List<object?> { D(("id", "AC1"), ("text", "done")) })), 0));
        if (taskBased) _store.Seed(new ItemSnapshot("T-1", "done", D((HierarchyFields.Type, "task"), (HierarchyFields.Parent, "S-1")), 0));
        _store.Seed(new ItemSnapshot("R-1", "passed", D((HierarchyFields.Type, "code-review"), (HierarchyFields.Parent, "S-1")), 0));
        _store.Seed(new ItemSnapshot("R-2", "passed", D((HierarchyFields.Type, "security-review"), (HierarchyFields.Parent, "S-1")), 0));
        _engine = EngineRig.Create(_store, def.Registry, def.Actions, def.ToEngineOptions(clock));
        var claimed = await Fire("claim", "dev", null, "dev");
        claimed.IsOk.ShouldBeTrue($"{claimed.Violation?.Code}: {claimed.Violation?.Message}");
    }

    private Task<Outcome<FireResult>> Fire(string trigger, string role, object? output, string actor) =>
        _engine.Fire(new Event("submit", "S-1", role, D(("trigger", trigger), ("actor", actor), ("output", output))), Ct);

    private async Task Refused(string role, object? output, string actor)
    {
        var result = await Fire("changes-requested", role, output, actor);
        result.IsOk.ShouldBeFalse("changes-requested was accepted");
        (await _store.Get("S-1", Ct))!.State.ShouldBe("merging");
        Directory.Exists(Worktree).ShouldBeTrue("a refusal keeps the worktree");
    }

    // TC46
    [Fact]
    public async Task A_dev_sends_a_refused_task_story_back_with_fresh_reviews_and_the_merge_worktree_goes()
    {
        await World();

        var sent = await Fire("changes-requested", "dev", Reviews(), "dev");

        sent.IsOk.ShouldBeTrue($"{sent.Violation?.Code}: {sent.Violation?.Message}");
        sent.Value!.AfterFailures.ShouldBeEmpty();
        (await _store.Get("S-1", Ct))!.State.ShouldBe("defined");
        Directory.Exists(Worktree).ShouldBeFalse();
        (await _store.Get("R-1", Ct))!.State.ShouldBe("passed");
        (await _store.Get("R-2", Ct))!.State.ShouldBe("passed");
        (await _store.Get("S-1.crn", Ct))!.State.ShouldBe("pending");
        (await _store.Get("S-1.srn", Ct))!.State.ShouldBe("pending");
    }

    // TC47
    [Fact]
    public async Task A_quick_fix_story_at_merging_cannot_use_changes_requested()
    {
        await World(taskBased: false);

        await Refused("dev", Reviews(), "dev");
    }

    // TC48
    [Fact]
    public async Task A_human_may_send_it_back_once_the_dev_lease_is_free_but_an_architect_and_a_foreign_dev_may_not()
    {
        await World();

        await Refused("architect", Reviews(), "arch");
        await Refused("qa", Reviews(), "qa");
        await Refused("dev", Reviews(), "other-dev");
        await Refused("human", Reviews(), "james");
        var released = await Fire("release", "dev", D(), "dev");
        released.IsOk.ShouldBeTrue($"{released.Violation?.Code}: {released.Violation?.Message}");
        var sent = await Fire("changes-requested", "human", Reviews(), "james");

        sent.IsOk.ShouldBeTrue($"{sent.Violation?.Code}: {sent.Violation?.Message}");
        (await _store.Get("S-1", Ct))!.State.ShouldBe("defined");
    }

    // TC49
    [Fact]
    public async Task Output_without_both_fresh_reviews_is_refused_and_nothing_changes()
    {
        await World();

        await Refused("dev", null, "dev");
        await Refused("dev", D(("items", new List<object?> { D(("type", "code-review"), ("title", "Code")) })), "dev");
    }
}
