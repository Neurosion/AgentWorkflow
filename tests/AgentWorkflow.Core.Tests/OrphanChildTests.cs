using Shouldly;
namespace AgentWorkflow.Core.Tests;

// A hard crash after the child creates but before the creator's step leaves an Open plan log and
// children tagged `origin-op`. The crash is simulated as in PlanResumeTests: RollForwardExecutor alone over a store that dies on "p".
public sealed class OrphanChildTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var d in _dirs.Where(Directory.Exists)) Directory.Delete(d, recursive: true);
    }

    public static TheoryData<bool> Kinds => new() { false, true };

    private sealed class MakeChild : ICommandSource
    {
        public IEnumerable<CommandSpec> Specs() =>
        [
            new("make-child", Effect.Writes, null, (ctx, _) =>
            {
                foreach (var key in ((string)ctx.Inputs["keys"]!).Split(','))
                    ctx.Writes.Add(new CreateItem($"{ctx.Item.Id}.{key}", "new", new Dictionary<string, object?> { ["parent"] = ctx.Item.Id }));
                return Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(null)));
            }),
        ];
    }

    private static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static CommandCall Call(string name, params (string, object?)[] inputs) => new(name, Dict(inputs));

    private static readonly ICommandRegistry Registry = CommandRegistry.Build([new BuiltIns(), new MakeChild()]).Value!;

    private static readonly ActionDefinition[] Actions =
    [
        new("split", "backlog", new EventMatch("submit", Dict(("trigger", "split"))), ["human"],
            Do: [Call("make-child", ("keys", "$keys")), Call("transition", ("to", "split"))]),
        new("drop", "backlog", new EventMatch("submit", Dict(("trigger", "drop"))), ["human"], Do: [Call("transition", ("to", "dropped"))]),
        new("child-ready", "new", new EventMatch("created"), ["system"], Do: [Call("transition", ("to", "ready"))]),
    ];

    private static Event Split(string keys = "a,b") => new("submit", "p", "human", Dict(("trigger", "split"), ("keys", keys)));

    private static Event Drop() => new("submit", "p", "human", Dict(("trigger", "drop")));

    private static readonly ExecutorOptions Once = new(MaxAttempts: 1);

    private async Task<IStateStore> NewStore(bool file)
    {
        var seed = new ItemSnapshot("p", "backlog", Dict(), 0);
        if (!file)
        {
            var mem = new InMemoryStateStore();
            mem.Seed(seed);
            return mem;
        }
        var dir = Path.Combine(Path.GetTempPath(), "ue-orphan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        var store = new FileStateStore(dir);
        (await store.Seed(seed, Ct)).IsOk.ShouldBeTrue();
        return store;
    }

    // Children are created, then the process dies applying "p": returns the plan id of the Open log.
    private static async Task<string> Crash(IStateStore store, IPlanLog log)
    {
        var plan = (await EngineRig.Create(store, Registry, Actions, log: log).DryRun(Split(), Ct)).Value!;
        var dying = new FailingStore(store, (id, _) => id == "p" ? new Violation("io-error", "down") : null);
        var crashed = await new RollForwardExecutor<Plan>(dying, log, Once).Execute(plan, Ct);
        crashed.Violation!.Code.ShouldBe("apply-failed");
        return plan.PlanId;
    }

    // (1) What a read shows after the crash.
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task After_a_crash_a_read_shows_unmoved_parent_orphans_tagged_with_the_plan_and_an_open_log(bool file)
    {
        var store = await NewStore(file);
        var log = new InMemoryPlanLog();
        var planId = await Crash(store, log);

        (await store.Get("p", Ct))!.State.ShouldBe("backlog");
        foreach (var key in new[] { "a", "b" })
        {
            var child = (await store.Get($"p.{key}", Ct))!;
            child.State.ShouldBe("ready"); // created straight into the post-cascade state
            child.Fields["origin-op"].ShouldBe($"{planId}:p.{key}");
        }
        var scan = await ((IItemIndex)store).Find(new ItemFilter(Fields: Dict(("parent", "p"))), Ct);
        scan.Select(i => i.Id).ShouldBe(["p.a", "p.b"]);
        (await log.OpenPlanIds(Ct)).Value.ShouldBe([planId]);
    }

    // (4) Detection: the engine lists Open plans with the items they touch and the items they created.
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Pending_lists_the_open_plan_with_its_creator_and_orphans(bool file)
    {
        var store = await NewStore(file);
        var log = new InMemoryPlanLog();
        var planId = await Crash(store, log);
        var engine = EngineRig.Create(store, Registry, Actions, log: log);

        var pending = (await engine.Pending(Ct)).Value!;

        var plan = pending.ShouldHaveSingleItem();
        plan.PlanId.ShouldBe(planId);
        plan.Touches.ShouldBe(["p"]);
        plan.Creates.ShouldBe(["p.a", "p.b"]);
    }

    // (2) Retry. Plan ids are fresh per Fire, so a retry cannot reuse the orphans by origin-op.
    // It is refused with plan-pending, which names the way out, instead of a bare item-exists.
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Retry_of_the_same_action_is_refused_while_its_plan_is_pending_and_adopting_finishes_it(bool file)
    {
        var store = await NewStore(file);
        var log = new InMemoryPlanLog();
        var planId = await Crash(store, log);
        var engine = EngineRig.Create(store, Registry, Actions, log: log);

        var retry = await engine.Fire(Split(), Ct);

        retry.Violation!.Code.ShouldBe("plan-pending");
        retry.Violation.Message.ShouldContain(planId);
        (await store.Get("p", Ct))!.State.ShouldBe("backlog");

        (await engine.Resolve(planId, PlanResolution.Adopt, Ct)).Value.ShouldBe(new ResumeResult(Completed: 1, RolledBack: 0, Unresolved: 0));
        (await store.Get("p", Ct))!.State.ShouldBe("split");
        (await store.Get("p.a", Ct))!.State.ShouldBe("ready");
        (await store.Get("p.b", Ct))!.State.ShouldBe("ready");
        (await engine.Pending(Ct)).Value.ShouldBeEmpty();
        (await ((IItemIndex)store).Find(new ItemFilter(Fields: Dict(("parent", "p"))), Ct)).Count.ShouldBe(2);
    }

    // (3) Abandoned action: the creator cannot move on while orphans are unresolved; discarding removes them and frees it.
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Creator_cannot_move_on_while_orphans_exist_until_the_plan_is_discarded(bool file)
    {
        var store = await NewStore(file);
        var log = new InMemoryPlanLog();
        var planId = await Crash(store, log);
        var engine = EngineRig.Create(store, Registry, Actions, log: log);

        var blocked = await engine.Fire(Drop(), Ct);

        blocked.Violation!.Code.ShouldBe("plan-pending");
        (await store.Get("p", Ct))!.State.ShouldBe("backlog");

        (await engine.Resolve(planId, PlanResolution.Discard, Ct)).Value.ShouldBe(new ResumeResult(Completed: 0, RolledBack: 1, Unresolved: 0));
        (await store.Get("p.a", Ct)).ShouldBeNull();
        (await store.Get("p.b", Ct)).ShouldBeNull();
        (await log.Read(planId, Ct)).Value!.Status.ShouldBe(LogStatus.RolledBack);

        (await engine.Fire(Drop(), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("p", Ct))!.State.ShouldBe("dropped");
    }

    [Fact]
    public async Task Resume_still_resolves_every_pending_plan()
    {
        var store = await NewStore(false);
        var log = new InMemoryPlanLog();
        await Crash(store, log);
        var engine = EngineRig.Create(store, Registry, Actions, log: log);

        (await engine.Resume(Ct)).Value.ShouldBe(new ResumeResult(Completed: 1, RolledBack: 0, Unresolved: 0));
        (await engine.Fire(Drop(), Ct)).Violation!.Code.ShouldNotBe("plan-pending");
    }

    [Fact]
    public async Task Resolve_reports_unknown_and_already_closed_plans()
    {
        var store = await NewStore(false);
        var log = new InMemoryPlanLog();
        var planId = await Crash(store, log);
        var engine = EngineRig.Create(store, Registry, Actions, log: log);

        (await engine.Resolve("nope", PlanResolution.Discard, Ct)).Violation!.Code.ShouldBe("unknown-plan");
        (await engine.Resolve(planId, PlanResolution.Discard, Ct)).IsOk.ShouldBeTrue();
        (await engine.Resolve(planId, PlanResolution.Discard, Ct)).Violation!.Code.ShouldBe("plan-not-open");
    }

    [Fact]
    public async Task A_plan_on_unrelated_items_is_not_blocked_by_a_pending_plan()
    {
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("p", "backlog", Dict(), 0));
        store.Seed(new ItemSnapshot("q", "backlog", Dict(), 0));
        var log = new InMemoryPlanLog();
        await Crash(store, log);

        var other = await EngineRig.Create(store, Registry, Actions, log: log)
            .Fire(new Event("submit", "q", "human", Dict(("trigger", "drop"))), Ct);

        other.IsOk.ShouldBeTrue(other.Violation?.Message);
    }
}
