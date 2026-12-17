using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Plan-log resume. A crash is simulated by running the
// roll-forward executor alone over a failing store: the process "dies" after some steps, leaving the log Open.
// Real engine, registry, stores and plan logs; the only double is FailingStore.
public sealed class PlanResumeTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ExecutorOptions Once = new(MaxAttempts: 1);

    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var d in _dirs.Where(Directory.Exists)) Directory.Delete(d, recursive: true);
    }

    public static TheoryData<bool> Kinds => new() { false, true };

    private static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static CommandCall Call(string name, params (string, object?)[] inputs) => new(name, Dict(inputs));

    private static readonly ICommandRegistry Registry =
        CommandRegistry.Build([new BuiltIns(), new HierarchyCommands(), new GateCommands()]).Value!;

    private static ItemSnapshot Item(string id, string state) => new(id, state, Dict(), 0);

    private async Task<IStateStore> NewStore(bool file, params ItemSnapshot[] items)
    {
        if (!file)
        {
            var mem = new InMemoryStateStore();
            foreach (var item in items) mem.Seed(item);
            return mem;
        }
        var dir = Path.Combine(Path.GetTempPath(), "ue-resume-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        var store = new FileStateStore(dir);
        foreach (var item in items) (await store.Seed(item, Ct)).IsOk.ShouldBeTrue();
        return store;
    }

    // A closed file log is deleted at Close, so it reads as unknown; the in-memory log keeps the closed record.
    private static async Task AssertClosed(IPlanLog log, string planId, LogStatus status, bool file)
    {
        var record = (await log.Read(planId, Ct)).Value;
        if (file) record.ShouldBeNull();
        else record!.Status.ShouldBe(status);
    }

    private IPlanLog NewLog(bool file)
    {
        if (!file) return new InMemoryPlanLog();
        var dir = Path.Combine(Path.GetTempPath(), "ue-resume-log-" + Guid.NewGuid().ToString("N"));
        _dirs.Add(dir);
        return new FilePlanLog(dir, TimeSpan.Zero); // zero age: Close deletes the marker at once
    }

    private static Event Go(string item = "i1") => new("submit", item, "human", Dict(("trigger", "go")));

    // go on i1: moves i1 to done and pings i2 (waiting -> pinged). Two plan steps, i1 first (parent-before-children order).
    private static readonly ActionDefinition[] PingActions =
    [
        new("go", "backlog", new EventMatch("submit", Dict(("trigger", "go"))), ["human"],
            Do: [Call("transition", ("to", "done")), Call("emit-to", ("item", "i2"), ("event", "ping"))]),
        new("pong", "waiting", new EventMatch("ping"), ["system"], Do: [Call("transition", ("to", "pinged"))]),
    ];

    private static Violation Down() => new("io-error", "down");

    // Plan with a healthy engine, then execute roll-forward only against a store that dies on i2.
    private static async Task<Plan> Crash(IStateStore healthy, IPlanLog log)
    {
        var engine = EngineRig.Create(healthy, Registry, PingActions, log: log);
        var plan = (await engine.DryRun(Go(), Ct)).Value!;
        plan.Steps.Select(s => s.ItemId).ShouldBe(["i1", "i2"]);
        var dying = new FailingStore(healthy, (id, _) => id == "i2" ? Down() : null);
        var crashed = await new RollForwardExecutor<Plan>(dying, log, Once).Execute(plan, Ct);
        crashed.Violation!.Code.ShouldBe("apply-failed");
        return plan;
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Resume_completes_a_plan_that_crashed_after_step_one_of_two(bool file)
    {
        var store = await NewStore(file, Item("i1", "backlog"), Item("i2", "waiting"));
        var log = NewLog(file);
        var plan = await Crash(store, log);
        (await store.Get("i1", Ct))!.State.ShouldBe("done");
        (await store.Get("i2", Ct))!.State.ShouldBe("waiting");
        (await log.OpenPlanIds(Ct)).Value.ShouldBe([plan.PlanId]);

        var tokenAfterStep1 = (await store.Get("i1", Ct))!.Token;
        var resumed = await EngineRig.Create(store, Registry, PingActions, log: log).Resume(Ct);

        resumed.IsOk.ShouldBeTrue(resumed.Violation?.Message);
        resumed.Value.ShouldBe(new ResumeResult(Completed: 1, RolledBack: 0, Unresolved: 0));
        (await store.Get("i2", Ct))!.State.ShouldBe("pinged");
        (await store.Get("i1", Ct))!.Token.ShouldBe(tokenAfterStep1); // applied step skipped, not re-applied
        await AssertClosed(log, plan.PlanId, LogStatus.Committed, file);
        (await log.OpenPlanIds(Ct)).Value.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Resume_with_a_permanently_failing_store_rolls_the_plan_back(bool file)
    {
        var store = await NewStore(file, Item("i1", "backlog"), Item("i2", "waiting"));
        var log = NewLog(file);
        var plan = await Crash(store, log);
        var permanentlyDown = new FailingStore(store, (id, _) => id == "i2" ? Down() : null);

        var resumed = await EngineRig.Create(permanentlyDown, Registry, PingActions, log: log, executorOptions: Once).Resume(Ct);

        resumed.IsOk.ShouldBeTrue(resumed.Violation?.Message);
        resumed.Value.ShouldBe(new ResumeResult(Completed: 0, RolledBack: 1, Unresolved: 0));
        (await store.Get("i1", Ct))!.State.ShouldBe("backlog");
        (await store.Get("i2", Ct))!.State.ShouldBe("waiting");
        await AssertClosed(log, plan.PlanId, LogStatus.RolledBack, file);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Second_resume_is_a_no_op(bool file)
    {
        var store = await NewStore(file, Item("i1", "backlog"), Item("i2", "waiting"));
        var log = NewLog(file);
        await Crash(store, log);
        var engine = EngineRig.Create(store, Registry, PingActions, log: log);
        (await engine.Resume(Ct)).Value.ShouldBe(new ResumeResult(1, 0, 0));
        var tokens = new[] { (await store.Get("i1", Ct))!.Token, (await store.Get("i2", Ct))!.Token };

        var again = await engine.Resume(Ct);

        again.Value.ShouldBe(new ResumeResult(0, 0, 0));
        new[] { (await store.Get("i1", Ct))!.Token, (await store.Get("i2", Ct))!.Token }.ShouldBe(tokens);
    }

    [Fact]
    public async Task Resume_with_no_logs_is_a_no_op()
    {
        var store = await NewStore(false, Item("i1", "backlog"));
        (await EngineRig.Create(store, Registry, PingActions).Resume(Ct)).Value.ShouldBe(new ResumeResult(0, 0, 0));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Normal_fire_leaves_no_open_plan(bool file)
    {
        var store = await NewStore(file, Item("i1", "backlog"), Item("i2", "waiting"));
        var log = NewLog(file);

        var fired = await EngineRig.Create(store, Registry, PingActions, log: log).Fire(Go(), Ct);

        fired.IsOk.ShouldBeTrue(fired.Violation?.Message);
        fired.Value!.Applied.ShouldBe(["go", "pong"]);
        (await log.OpenPlanIds(Ct)).Value.ShouldBeEmpty();
    }

    // A veto anywhere in the cascade writes nothing and leaves no log.
    [Fact]
    public async Task Vetoed_cascade_event_writes_nothing_and_leaves_no_log()
    {
        var store = await NewStore(false, Item("i1", "backlog"), Item("i2", "waiting"));
        var log = new InMemoryPlanLog();
        ActionDefinition[] actions =
        [
            PingActions[0],
            new("pong", "waiting", new EventMatch("ping"), ["system"],
                Before: [Call("require", ("value", false), ("code", "vetoed"))], Do: [Call("transition", ("to", "pinged"))]),
        ];

        var fired = await EngineRig.Create(store, Registry, actions, log: log).Fire(Go(), Ct);

        fired.Violation!.Code.ShouldBe("vetoed");
        (await store.Get("i1", Ct))!.State.ShouldBe("backlog");
        (await store.Get("i2", Ct))!.State.ShouldBe("waiting");
        (await log.OpenPlanIds(Ct)).Value.ShouldBeEmpty();
    }

    // ---- after-effect replay and crash window ----

    private sealed class Recorder : ICommandSource
    {
        public List<(string Id, string State, object? V)> Runs { get; } = [];

        public IEnumerable<CommandSpec> Specs()
        {
            yield return new CommandSpec("record", Effect.Reads, null, (ctx, _) =>
            {
                Runs.Add((ctx.Item.Id, ctx.Item.State, ctx.Inputs.GetValueOrDefault("v")));
                return Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(null)));
            });
        }
    }

    private static (ICommandRegistry Registry, Recorder Rec) RecordingRegistry()
    {
        var rec = new Recorder();
        return (CommandRegistry.Build([new BuiltIns(), new HierarchyCommands(), new GateCommands(), rec]).Value!, rec);
    }

    // PingActions plus an `after` on go that reads the plan-time bag ($trigger = "go").
    private static readonly ActionDefinition[] EffectActions =
    [
        PingActions[0] with { After = [Call("record", ("v", "$trigger"))] },
        PingActions[1],
    ];

    private sealed class CrashException : Exception;

    // Simulates process death between store.Apply and log.Applied for one item, once.
    private sealed class CrashOnAppliedLog(IPlanLog inner, string itemId) : IPlanLog
    {
        private bool _crashed;

        public Task<Outcome<bool>> Begin(string planId, IPlanSteps steps, IUndoable undo, IHasEffects effects, CancellationToken ct = default) =>
            inner.Begin(planId, steps, undo, effects, ct);

        public Task<Outcome<bool>> Applied(string planId, LogApplied entry, CancellationToken ct = default)
        {
            if (entry.ItemId != itemId || _crashed) return inner.Applied(planId, entry, ct);
            _crashed = true;
            throw new CrashException();
        }

        public Task<Outcome<IReadOnlyList<LogApplied>>> AppliedSoFar(string planId, CancellationToken ct = default) => inner.AppliedSoFar(planId, ct);

        public Task<Outcome<bool>> Close(string planId, LogStatus status, CancellationToken ct = default) => inner.Close(planId, status, ct);

        public Task<Outcome<IReadOnlyList<string>>> OpenPlanIds(CancellationToken ct = default) => inner.OpenPlanIds(ct);

        public Task<Outcome<PlanLogRecord?>> Read(string planId, CancellationToken ct = default) => inner.Read(planId, ct);
    }

    private static async Task<Plan> CrashAfterStore(IStateStore store, IPlanLog log, string crashItem, ActionDefinition[] actions, ICommandRegistry registry)
    {
        var plan = (await EngineRig.Create(store, registry, actions, log: log).DryRun(Go(), Ct)).Value!;
        await Should.ThrowAsync<CrashException>(() => new RollForwardExecutor<Plan>(store, new CrashOnAppliedLog(log, crashItem), Once).Execute(plan, Ct));
        return plan;
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Resume_replays_after_effects_of_a_fully_applied_open_plan_exactly_once(bool file)
    {
        var (registry, rec) = RecordingRegistry();
        var store = await NewStore(file, Item("i1", "backlog"), Item("i2", "waiting"));
        var log = NewLog(file);
        var plan = (await EngineRig.Create(store, registry, EffectActions, log: log).DryRun(Go(), Ct)).Value!;
        (await new RollForwardExecutor<Plan>(store, log, Once).Execute(plan, Ct)).IsOk.ShouldBeTrue();
        (await log.Read(plan.PlanId, Ct)).Value!.Status.ShouldBe(LogStatus.Open); // died before effects + close
        rec.Runs.ShouldBeEmpty();
        var engine = EngineRig.Create(store, registry, EffectActions, log: log);

        (await engine.Resume(Ct)).Value.ShouldBe(new ResumeResult(1, 0, 0));
        (await engine.Resume(Ct)).Value.ShouldBe(new ResumeResult(0, 0, 0));

        rec.Runs.ShouldBe([("i1", "done", "go")]);
        await AssertClosed(log, plan.PlanId, LogStatus.Committed, file);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Resume_of_a_half_applied_plan_finishes_it_then_runs_effects_once(bool file)
    {
        var (registry, rec) = RecordingRegistry();
        var store = await NewStore(file, Item("i1", "backlog"), Item("i2", "waiting"));
        var log = NewLog(file);
        var dying = new FailingStore(store, (id, _) => id == "i2" ? Down() : null);
        var plan = (await EngineRig.Create(store, registry, EffectActions, log: log).DryRun(Go(), Ct)).Value!;
        (await new RollForwardExecutor<Plan>(dying, log, Once).Execute(plan, Ct)).IsOk.ShouldBeFalse();

        (await EngineRig.Create(store, registry, EffectActions, log: log).Resume(Ct)).Value.ShouldBe(new ResumeResult(1, 0, 0));

        (await store.Get("i2", Ct))!.State.ShouldBe("pinged");
        rec.Runs.ShouldBe([("i1", "done", "go")]);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Normal_fire_runs_effects_once_and_resume_does_not_replay_them(bool file)
    {
        var (registry, rec) = RecordingRegistry();
        var store = await NewStore(file, Item("i1", "backlog"), Item("i2", "waiting"));
        var log = NewLog(file);
        var engine = EngineRig.Create(store, registry, EffectActions, log: log);

        (await engine.Fire(Go(), Ct)).IsOk.ShouldBeTrue();
        (await engine.Resume(Ct)).Value.ShouldBe(new ResumeResult(0, 0, 0));

        rec.Runs.Count.ShouldBe(1);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Resume_adopts_a_step_applied_to_the_store_but_not_logged(bool file)
    {
        var (registry, rec) = RecordingRegistry();
        var store = await NewStore(file, Item("i1", "backlog"), Item("i2", "waiting"));
        var log = NewLog(file);
        var plan = await CrashAfterStore(store, log, "i2", EffectActions, registry);
        (await log.AppliedSoFar(plan.PlanId, Ct)).Value!.Select(a => a.ItemId).ShouldBe(["i1"]);
        var i2Token = (await store.Get("i2", Ct))!.Token;
        (await store.Get("i2", Ct))!.State.ShouldBe("pinged");

        var resumed = await EngineRig.Create(store, registry, EffectActions, log: log).Resume(Ct);

        resumed.Value.ShouldBe(new ResumeResult(1, 0, 0)); // no plan-stale, no rollback
        (await store.Get("i2", Ct))!.Token.ShouldBe(i2Token); // not re-applied
        if (!file) (await log.AppliedSoFar(plan.PlanId, Ct)).Value!.ShouldContain(new LogApplied("i2", i2Token)); // a swept file log has no entries
        await AssertClosed(log, plan.PlanId, LogStatus.Committed, file);
        rec.Runs.Count.ShouldBe(1);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Adopted_first_step_is_rolled_back_normally_when_a_later_step_cannot_finish(bool file)
    {
        var (registry, _) = RecordingRegistry();
        var store = await NewStore(file, Item("i1", "backlog"), Item("i2", "waiting"));
        var log = NewLog(file);
        var plan = await CrashAfterStore(store, log, "i1", EffectActions, registry);
        (await log.AppliedSoFar(plan.PlanId, Ct)).Value.ShouldBeEmpty();
        (await store.Get("i1", Ct))!.State.ShouldBe("done");
        var down = new FailingStore(store, (id, _) => id == "i2" ? Down() : null);

        var resumed = await EngineRig.Create(down, registry, EffectActions, log: log, executorOptions: Once).Resume(Ct);

        resumed.Value.ShouldBe(new ResumeResult(0, 1, 0));
        (await store.Get("i1", Ct))!.State.ShouldBe("backlog");
        (await store.Get("i2", Ct))!.State.ShouldBe("waiting");
        await AssertClosed(log, plan.PlanId, LogStatus.RolledBack, file);
    }

    [Fact]
    public async Task A_moved_item_that_does_not_match_the_post_state_is_still_plan_stale()
    {
        var (registry, _) = RecordingRegistry();
        var store = await NewStore(false, Item("i1", "backlog"), Item("i2", "waiting"));
        var log = new InMemoryPlanLog();
        var plan = await CrashAfterStore(store, log, "i1", EffectActions, registry);
        var i1 = (await store.Get("i1", Ct))!;
        (await store.Apply("i1", i1.Token, [new SetState("elsewhere")], Ct)).IsOk.ShouldBeTrue();

        var resumed = await EngineRig.Create(store, registry, EffectActions, log: log, executorOptions: Once).Resume(Ct);

        resumed.Value.ShouldBe(new ResumeResult(0, 1, 0)); // nothing adopted: plan-stale, log closed with nothing to undo
        (await store.Get("i1", Ct))!.State.ShouldBe("elsewhere");
        (await store.Get("i2", Ct))!.State.ShouldBe("waiting");
        await AssertClosed(log, plan.PlanId, LogStatus.RolledBack, file: false);
    }
}
