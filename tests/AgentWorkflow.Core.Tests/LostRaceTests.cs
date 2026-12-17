using Shouldly;
namespace AgentWorkflow.Core.Tests;

// PlanningEngine.Fire makes one attempt per call. A lost race comes back as its violation (PlanCodes.IsLostRace) with nothing written;
// the caller decides whether to try again. Real engine, registry, in-memory store with sidecar leases and plan log.
public sealed class LostRaceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static CommandCall Call(string name, params (string, object?)[] inputs) => new(name, Dict(inputs));

    private static readonly ICommandRegistry Registry = CommandRegistry.Build([new BuiltIns(), new HierarchyCommands()]).Value!;

    private static readonly ActionDefinition[] Actions =
    [
        new("go", "backlog", new EventMatch("submit", Dict(("trigger", "go"))), ["human"],
            Do: [Call("transition", ("to", "done")), Call("emit-to", ("item", "i2"), ("event", "ping"))]),
        new("pong", "waiting", new EventMatch("ping"), ["system"], Do: [Call("transition", ("to", "pinged"))]),
    ];

    private static readonly Event Go = new("submit", "i1", "human", Dict(("trigger", "go")));

    private sealed class Rig
    {
        public InMemoryStateStore Store { get; } = new();

        public Rig()
        {
            Store.Seed(new ItemSnapshot("i1", "backlog", Dict(), 0));
            Store.Seed(new ItemSnapshot("i2", "waiting", Dict(), 0));
        }

        public PlanningEngine Engine(IStateStore? store = null, ExecutorOptions? options = null) =>
            new(store ?? Store, Registry, Actions, new InMemoryPlanLog(), executorOptions: options);
    }

    [Fact]
    public async Task A_held_lease_is_one_attempt_and_plan_contended()
    {
        var rig = new Rig();
        await rig.Store.Acquire("i2", "rival", TimeSpan.FromMinutes(1), Ct);

        var fired = await rig.Engine().Fire(Go, Ct);

        fired.Violation!.Code.ShouldBe("plan-contended");
        PlanCodes.IsLostRace(fired.Violation).ShouldBeTrue();
        (await rig.Store.Get("i1", Ct))!.State.ShouldBe("backlog");
    }

    [Fact]
    public async Task A_second_call_after_the_rival_releases_wins()
    {
        var rig = new Rig();
        var rival = (await rig.Store.Acquire("i2", "rival", TimeSpan.FromMinutes(1), Ct)).Value!;
        var engine = rig.Engine();

        (await engine.Fire(Go, Ct)).IsOk.ShouldBeFalse();
        await rig.Store.Release(rival, Ct);
        var fired = await engine.Fire(Go, Ct);

        fired.IsOk.ShouldBeTrue(fired.Violation?.Message);
        (await rig.Store.Get("i1", Ct))!.State.ShouldBe("done");
        (await rig.Store.Get("i2", Ct))!.State.ShouldBe("pinged");
    }

    [Fact]
    public async Task Non_lost_race_violations_are_not_lost_races()
    {
        var rig = new Rig();

        var denied = await rig.Engine().Fire(new Event("submit", "i1", "stranger", Dict(("trigger", "go"))), Ct);
        var none = await rig.Engine().Fire(new Event("submit", "i1", "human", Dict(("trigger", "nope"))), Ct);

        PlanCodes.IsLostRace(denied.Violation!).ShouldBeFalse();
        none.Violation!.Code.ShouldBe("no-action");
        PlanCodes.IsLostRace(none.Violation).ShouldBeFalse();
    }

    [Fact]
    public async Task A_rolled_back_run_is_not_a_lost_race()
    {
        var rig = new Rig();
        var flaky = new FailingStore(rig.Store, (id, n) => id == "i2" ? new Violation("io-error", "down") : null);

        var fired = await rig.Engine(flaky, options: new ExecutorOptions(MaxAttempts: 1)).Fire(Go, Ct);

        fired.Violation!.Code.ShouldBe("rolled-back");
        PlanCodes.IsLostRace(fired.Violation).ShouldBeFalse();
        flaky.Calls("i2").ShouldBe(1);
    }

    // A planning-time stale-token (the overlay saw the item move under it) is a lost race: nothing was written.
    [Fact]
    public async Task A_stale_read_is_a_lost_race_with_nothing_written()
    {
        var rig = new Rig();

        var fired = await rig.Engine(new StaleOnceStore(rig.Store)).Fire(Go, Ct);

        PlanCodes.IsLostRace(fired.Violation!).ShouldBeTrue(fired.Violation!.Code);
        (await rig.Store.Get("i1", Ct))!.State.ShouldBe("backlog");
    }

    // Reports plan-stale from the first execution's read-verify by moving i2 behind the planner's back exactly once.
    private sealed class StaleOnceStore(InMemoryStateStore inner) : IStateStore, IItemIndex, IItemCreator, IItemLeaser
    {
        private int _gets;

        public async Task<ItemSnapshot?> Get(string itemId, CancellationToken ct)
        {
            var snap = await inner.Get(itemId, ct);
            // Third read of i2 is the executor's verify: bump it once between planning and verify.
            if (itemId == "i2" && Interlocked.Increment(ref _gets) == 2) await inner.Apply("i2", snap!.Token, [new SetField("poke", 1L)], ct);
            return snap;
        }

        public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
            inner.Apply(itemId, expectedToken, ops, ct);

        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) => inner.Find(filter, ct);

        public Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default) => ((IItemCreator)inner).Create(seed, ct);

        public Task<Outcome<LeaseHandle>> Acquire(string itemId, string owner, TimeSpan ttl, CancellationToken ct = default) =>
            inner.Acquire(itemId, owner, ttl, ct);

        public Task<Outcome<bool>> Release(LeaseHandle handle, CancellationToken ct = default) => inner.Release(handle, ct);
    }
}
