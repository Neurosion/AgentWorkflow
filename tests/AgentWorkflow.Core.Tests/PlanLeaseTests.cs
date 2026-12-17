using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Field-lease fallback (a store without IItemLeaser) over a real InMemoryStateStore hidden behind FieldLeaseStore, real
// registry/engine/log. Doubles: FieldLeaseStore (injected Apply faults, call log), a fixed TimeProvider and a capturing inner
// executor for the direct view tests. The sidecar path is covered in the last section.
public sealed class PlanLeaseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ExecutorOptions Once = new(MaxAttempts: 1);

    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CapturingInner : IPlanExecutor<Plan>
    {
        public Plan? Seen { get; private set; }

        public Task<Outcome<ExecResult>> Execute(Plan plan, CancellationToken ct = default)
        {
            Seen = plan;
            return Task.FromResult<Outcome<ExecResult>>(new Outcome<ExecResult>.Ok(new ExecResult([], [], [], false)));
        }
    }

    private static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static CommandCall Call(string name, params (string, object?)[] inputs) => new(name, Dict(inputs));

    private static readonly ICommandRegistry Registry =
        CommandRegistry.Build([new BuiltIns(), new HierarchyCommands(), new GateCommands()]).Value!;

    // go on `first` moves it to done and pings `second` (waiting -> pinged). Steps are [first, second].
    private static ActionDefinition[] Ping(string second) =>
    [
        new("go", "backlog", new EventMatch("submit", Dict(("trigger", "go"))), ["human"],
            Do: [Call("transition", ("to", "done")), Call("emit-to", ("item", second), ("event", "ping"))]),
        new("pong", "waiting", new EventMatch("ping"), ["system"], Do: [Call("transition", ("to", "pinged"))]),
    ];

    private static FieldLeaseStore Store(params (string Id, string State)[] items)
    {
        var store = new InMemoryStateStore();
        foreach (var (id, state) in items) store.Seed(new ItemSnapshot(id, state, Dict(), 0));
        return new FieldLeaseStore(store);
    }

    private static Event Go(string item) => new("submit", item, "human", Dict(("trigger", "go")));

    private static PlanningEngine Engine(IStateStore store, IPlanLog log, string second, FixedTime? clock = null, ExecutorOptions? options = null) =>
        new(store, Registry, Ping(second), log, executorOptions: options, leaseTtl: TimeSpan.FromSeconds(30), clock: clock ?? new FixedTime(T0));

    private static void NoLease(ItemSnapshot item)
    {
        item.Fields.GetValueOrDefault("plan-lease").ShouldBeNull();
        item.Fields.GetValueOrDefault("plan-lease-until").ShouldBeNull();
    }

    [Fact]
    public async Task Success_leaves_no_lease_fields()
    {
        var store = Store(("i1", "backlog"), ("i2", "waiting"));

        var fired = await Engine(store, new InMemoryPlanLog(), "i2").Fire(Go("i1"), Ct);

        fired.IsOk.ShouldBeTrue(fired.Violation?.Message);
        (await store.Get("i1", Ct))!.State.ShouldBe("done");
        (await store.Get("i2", Ct))!.State.ShouldBe("pinged");
        NoLease((await store.Get("i1", Ct))!);
        NoLease((await store.Get("i2", Ct))!);
    }

    [Fact]
    public async Task Contended_plan_aborts_with_no_write_and_no_lingering_lease()
    {
        var store = Store(("i1", "backlog"), ("i2", "waiting"));
        var rival = (await store.Apply("i2", 0, [new SetField("plan-lease", "rival"), new SetField("plan-lease-until", T0.AddSeconds(10).ToString("o"))], Ct)).Value!;
        var i1Before = (await store.Get("i1", Ct))!;
        var log = new InMemoryPlanLog();

        var fired = await Engine(store, log, "i2").Fire(Go("i1"), Ct);

        fired.Violation!.Code.ShouldBe("plan-contended");
        fired.Violation.Message.ShouldContain("i2");
        PlanCodes.IsLostRace(fired.Violation).ShouldBeTrue();
        (await store.Get("i1", Ct))!.ShouldBe(i1Before);
        (await store.Get("i2", Ct))!.ShouldBe(rival);
        (await log.OpenPlanIds(Ct)).Value.ShouldBeEmpty();
    }

    [Fact]
    public async Task Expired_lease_is_taken_over_and_cleared()
    {
        var store = Store(("i1", "backlog"), ("i2", "waiting"));
        await store.Apply("i2", 0, [new SetField("plan-lease", "dead"), new SetField("plan-lease-until", T0.AddSeconds(-1).ToString("o"))], Ct);

        var fired = await Engine(store, new InMemoryPlanLog(), "i2").Fire(Go("i1"), Ct);

        fired.IsOk.ShouldBeTrue(fired.Violation?.Message);
        (await store.Get("i2", Ct))!.State.ShouldBe("pinged");
        NoLease((await store.Get("i2", Ct))!);
    }

    [Fact]
    public async Task Lease_expiring_between_attempts_unblocks_the_item()
    {
        var store = Store(("i1", "backlog"), ("i2", "waiting"));
        await store.Apply("i2", 0, [new SetField("plan-lease", "slow"), new SetField("plan-lease-until", T0.AddSeconds(10).ToString("o"))], Ct);
        var clock = new FixedTime(T0);
        var engine = Engine(store, new InMemoryPlanLog(), "i2", clock);

        (await engine.Fire(Go("i1"), Ct)).Violation!.Code.ShouldBe("plan-contended");
        clock.Now = T0.AddSeconds(11);

        (await engine.Fire(Go("i1"), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task Mid_plan_failure_rolls_back_and_clears_every_lease()
    {
        var inner = Store(("i1", "backlog"), ("i2", "waiting"));
        // Call 1 per item is the lease write; the second Apply on i2 (the plan step) fails once.
        var flaky = new FieldLeaseStore(inner, (id, n) => id == "i2" && n == 2 ? new Violation("io-error", "down") : null);

        var fired = await Engine(flaky, new InMemoryPlanLog(), "i2", options: Once).Fire(Go("i1"), Ct);

        fired.IsOk.ShouldBeFalse();
        fired.Violation!.Code.ShouldBe("rolled-back");
        var i1 = (await inner.Get("i1", Ct))!;
        i1.State.ShouldBe("backlog");
        NoLease(i1);
        var i2 = (await inner.Get("i2", Ct))!;
        i2.State.ShouldBe("waiting");
        NoLease(i2);
    }

    [Fact]
    public async Task Leases_are_taken_in_ordinal_item_order_not_step_order()
    {
        var inner = Store(("z1", "backlog"), ("a2", "waiting"));
        var calls = new List<string>();
        var recording = new FieldLeaseStore(inner, (id, _) =>
        {
            lock (calls) calls.Add(id);
            return null;
        });

        var fired = await Engine(recording, new InMemoryPlanLog(), "a2").Fire(Go("z1"), Ct);

        fired.IsOk.ShouldBeTrue(fired.Violation?.Message);
        calls.Take(2).ShouldBe(["a2", "z1"]); // steps are [z1, a2]
        calls.Skip(2).ShouldBe(["z1", "a2"]);
    }

    [Fact]
    public async Task Created_only_plan_takes_no_lease()
    {
        var inner = Store();
        var recording = new FieldLeaseStore(inner, (_, _) => null);
        var capture = new CapturingInner();
        var step = new PlannedStep("new", 0, [new CreateItem("new", "open", new Dictionary<string, object?>())]);
        var plan = new Plan("p", [step], [new PreImage("new", null)], [], [], [], []);
        var lease = new PlanLeaseExecutor<Plan>(capture, recording, Rewrite, clock: new FixedTime(T0));

        var result = await lease.Execute(plan, Ct);

        result.IsOk.ShouldBeTrue();
        recording.Calls("new").ShouldBe(0);
        capture.Seen.ShouldBeSameAs(plan);
    }

    private static Plan Rewrite(Plan p, IReadOnlyList<PlannedStep> steps, IReadOnlyList<ReadEntry> reads, IReadOnlyList<PreImage> images) =>
        p with { Steps = steps, Reads = reads, PreImages = images };

    [Fact]
    public async Task Inner_sees_new_tokens_cleared_ops_and_pre_images_without_lease_fields()
    {
        var inner = Store(("a", "open"), ("b", "open"));
        var a0 = (await inner.Get("a", Ct))!;
        var b0 = (await inner.Get("b", Ct))!;
        var capture = new CapturingInner();
        var plan = new Plan("p",
            [new PlannedStep("b", b0.Token, [new SetState("done")]), new PlannedStep("a", a0.Token, [new SetState("done")])],
            [new PreImage("b", b0), new PreImage("a", a0)],
            [new ReadEntry("a", a0.Token), new ReadEntry("b", b0.Token)], [], [], []);

        var result = await new PlanLeaseExecutor<Plan>(capture, inner, Rewrite, clock: new FixedTime(T0)).Execute(plan, Ct);

        result.IsOk.ShouldBeTrue();
        var seen = capture.Seen!;
        var a1 = (await inner.Get("a", Ct))!;
        var b1 = (await inner.Get("b", Ct))!;
        a1.Fields["plan-lease"].ShouldBe("p");
        a1.Fields["plan-lease-until"].ShouldBe(T0.AddSeconds(30).ToString("o"));
        seen.Steps.Select(s => (s.ItemId, s.BaseToken)).ShouldBe([("b", b1.Token), ("a", a1.Token)]);
        seen.Reads.ShouldBe([new ReadEntry("a", a1.Token), new ReadEntry("b", b1.Token)]);
        seen.Steps.ShouldAllBe(s => s.Ops.OfType<SetField>().Count(f => f.Value == null) == 2);
        seen.PreImages.ShouldAllBe(p => p.Before!.Fields.Count == 0);
    }

    [Fact]
    public async Task Item_changed_content_since_planning_releases_and_returns_plan_stale()
    {
        var inner = Store(("a", "open"), ("b", "open"));
        var a0 = (await inner.Get("a", Ct))!;
        var b0 = (await inner.Get("b", Ct))!;
        var stalePre = a0 with { Fields = Dict(("x", 1L)) }; // pre-image disagrees with the store
        var plan = new Plan("p",
            [new PlannedStep("a", a0.Token, [new SetState("done")]), new PlannedStep("b", b0.Token, [new SetState("done")])],
            [new PreImage("a", stalePre), new PreImage("b", b0)], [], [], [], []);
        var capture = new CapturingInner();

        var result = await new PlanLeaseExecutor<Plan>(capture, inner, Rewrite, clock: new FixedTime(T0)).Execute(plan, Ct);

        result.Violation!.Code.ShouldBe("plan-stale");
        capture.Seen.ShouldBeNull();
        NoLease((await inner.Get("a", Ct))!);
        NoLease((await inner.Get("b", Ct))!);
    }

    [Fact]
    public async Task Resume_finishes_a_crashed_plan_that_still_holds_a_lease_and_clears_it()
    {
        var inner = Store(("i1", "backlog"), ("i2", "waiting"));
        var log = new InMemoryPlanLog();
        var clock = new FixedTime(T0);
        var planned = (await Engine(inner, log, "i2", clock).DryRun(Go("i1"), Ct)).Value!;
        // Dies after the first apply on i2 (the lease): the step fails and the release fails too, so the lease stays.
        var dying = new FieldLeaseStore(inner, (id, n) => id == "i2" && n >= 2 ? new Violation("io-error", "down") : null);
        var crashing = new PlanLeaseExecutor<Plan>(
            new RollForwardExecutor<Plan>(dying, log, Once), dying, Rewrite, Once, clock: clock);

        var crashed = await crashing.Execute(planned, Ct);

        crashed.Violation!.Code.ShouldBe("apply-failed");
        (await inner.Get("i1", Ct))!.State.ShouldBe("done");
        (await inner.Get("i2", Ct))!.Fields["plan-lease"].ShouldBe(planned.PlanId);
        (await log.OpenPlanIds(Ct)).Value.ShouldBe([planned.PlanId]);

        // The lease is still live until its TTL passes; recovery waits for it (plan-live) rather than contending.
        clock.Now = T0.AddDays(1);
        var resumed = await Engine(inner, log, "i2", clock).Resume(Ct);

        (resumed.Value!.Completed, resumed.Value.RolledBack, resumed.Value.Unresolved).ShouldBe((1, 0, 0));
        (await inner.Get("i2", Ct))!.State.ShouldBe("pinged");
        NoLease((await inner.Get("i1", Ct))!);
        NoLease((await inner.Get("i2", Ct))!);
        (await log.Read(planned.PlanId, Ct)).Value!.Status.ShouldBe(LogStatus.Committed);
    }

    // ---- Sidecar leases (store offers IItemLeaser) ----

    private sealed class RecordingLeaser(InMemoryStateStore inner) : IStateStore, IItemIndex, IItemLeaser
    {
        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) => inner.Find(filter, ct);

        public List<string> Log { get; } = [];

        public int Applies { get; private set; }

        public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) => inner.Get(itemId, ct);

        public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct)
        {
            Applies++;
            return inner.Apply(itemId, expectedToken, ops, ct);
        }

        public async Task<Outcome<LeaseHandle>> Acquire(string itemId, string owner, TimeSpan ttl, CancellationToken ct = default)
        {
            lock (Log) Log.Add("acquire " + itemId);
            return await inner.Acquire(itemId, owner, ttl, ct);
        }

        public Task<Outcome<bool>> Release(LeaseHandle handle, CancellationToken ct = default)
        {
            lock (Log) Log.Add("release " + handle.ItemId);
            return inner.Release(handle, ct);
        }
    }

    private static InMemoryStateStore Plain(params (string Id, string State)[] items)
    {
        var store = new InMemoryStateStore(new FixedTime(T0));
        foreach (var (id, state) in items) store.Seed(new ItemSnapshot(id, state, Dict(), 0));
        return store;
    }

    [Fact]
    public async Task Sidecar_leases_write_no_fields_and_release_after_success()
    {
        var store = Plain(("i1", "backlog"), ("i2", "waiting"));
        var recording = new RecordingLeaser(store);

        var fired = await Engine(recording, new InMemoryPlanLog(), "i2").Fire(Go("i1"), Ct);

        fired.IsOk.ShouldBeTrue(fired.Violation?.Message);
        recording.Applies.ShouldBe(2); // only the two plan steps; no lease write, no token rewrite
        NoLease((await store.Get("i1", Ct))!);
        NoLease((await store.Get("i2", Ct))!);
        (await store.Acquire("i1", "later", TimeSpan.FromSeconds(1), Ct)).IsOk.ShouldBeTrue();
        (await store.Acquire("i2", "later", TimeSpan.FromSeconds(1), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task Sidecar_leases_are_acquired_in_ordinal_order_and_released_after()
    {
        var recording = new RecordingLeaser(Plain(("z1", "backlog"), ("a2", "waiting")));

        var fired = await Engine(recording, new InMemoryPlanLog(), "a2").Fire(Go("z1"), Ct);

        fired.IsOk.ShouldBeTrue(fired.Violation?.Message);
        recording.Log.ShouldBe(["acquire a2", "acquire z1", "release z1", "release a2"]);
    }

    [Fact]
    public async Task Sidecar_contention_aborts_with_no_write_and_releases_those_already_taken()
    {
        var store = Plain(("a1", "backlog"), ("z2", "waiting"));
        (await store.Acquire("z2", "rival", TimeSpan.FromSeconds(10), Ct)).IsOk.ShouldBeTrue();
        var recording = new RecordingLeaser(store);
        var a1 = (await store.Get("a1", Ct))!;

        var fired = await Engine(recording, new InMemoryPlanLog(), "z2").Fire(Go("a1"), Ct);

        fired.Violation!.Code.ShouldBe("plan-contended");
        recording.Log.ShouldBe(["acquire a1", "acquire z2", "release a1"]);
        recording.Applies.ShouldBe(0);
        (await store.Get("a1", Ct))!.ShouldBe(a1);
        (await store.Get("z2", Ct))!.State.ShouldBe("waiting");
    }

    [Fact]
    public async Task Sidecar_leases_are_released_when_the_plan_rolls_back()
    {
        var inner = Plain(("i1", "backlog"), ("i2", "waiting"));
        var flaky = new FailingStore(inner, (id, n) => id == "i2" && n == 1 ? new Violation("io-error", "down") : null);

        var fired = await Engine(flaky, new InMemoryPlanLog(), "i2", options: Once).Fire(Go("i1"), Ct);

        fired.Violation!.Code.ShouldBe("rolled-back");
        (await inner.Acquire("i1", "later", TimeSpan.FromSeconds(1), Ct)).IsOk.ShouldBeTrue();
        (await inner.Acquire("i2", "later", TimeSpan.FromSeconds(1), Ct)).IsOk.ShouldBeTrue();
        (await inner.Get("i1", Ct))!.State.ShouldBe("backlog");
    }
}
