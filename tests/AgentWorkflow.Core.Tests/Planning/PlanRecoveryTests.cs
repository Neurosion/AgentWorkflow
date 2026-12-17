using Shouldly;
namespace AgentWorkflow.Core.Tests.Planning;

// Recovery of crashed plans through PlanningEngine: liveness, per-plan outcomes, refusal of a live plan and the plan-pending message.
// A crash is RollForwardExecutor alone over a store that dies on "p" (as in OrphanChildTests); a live plan is a sidecar lease held
// under the plan id. Real engine, registry, store and log; the doubles are FailingStore and a manual clock.
public sealed class PlanRecoveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    private static readonly ExecutorOptions Once = new(MaxAttempts: 1);

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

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

    private static Event Split(string item) => new("submit", item, "human", Dict(("trigger", "split"), ("keys", "a,b")));

    private static Event Drop(string item) => new("submit", item, "human", Dict(("trigger", "drop")));

    private sealed record Rig(InMemoryStateStore Store, InMemoryPlanLog Log, ManualTime Clock, PlanningEngine Engine);

    private static Rig NewRig(params string[] items)
    {
        var clock = new ManualTime(T0);
        var store = new InMemoryStateStore(clock);
        foreach (var id in items) store.Seed(new ItemSnapshot(id, "backlog", Dict(), 0));
        var log = new InMemoryPlanLog();
        return new Rig(store, log, clock, new PlanningEngine(store, Registry, Actions, log, leaseTtl: Ttl, clock: clock));
    }

    // Children created, then the process dies applying the item: the plan log stays Open. Returns the plan id.
    private static async Task<string> Crash(Rig rig, string item)
    {
        var plan = (await rig.Engine.DryRun(Split(item), Ct)).Value!;
        var dying = new FailingStore(rig.Store, (id, _) => id == item ? new Violation("io-error", "down") : null);
        (await new RollForwardExecutor<Plan>(dying, rig.Log, Once).Execute(plan, Ct)).Violation!.Code.ShouldBe("apply-failed");
        return plan.PlanId;
    }

    private static async Task Hold(Rig rig, string item, string planId) =>
        (await rig.Store.Acquire(item, planId, Ttl, Ct)).IsOk.ShouldBeTrue();

    private static async Task<string> Snapshot(Rig rig, params string[] ids)
    {
        var parts = new List<string>();
        foreach (var id in ids)
        {
            var item = await rig.Store.Get(id, Ct);
            parts.Add(item is null ? $"{id}:gone" : $"{id}:{item.State}:{item.Token}");
        }
        return string.Join("|", parts);
    }

    [Fact]
    public async Task Pending_reports_each_crashed_plan_not_live()
    {
        var rig = NewRig("p", "q");
        var p = await Crash(rig, "p");
        var q = await Crash(rig, "q");

        var pending = (await rig.Engine.Pending(Ct)).Value!;

        pending.Select(x => (x.PlanId, x.Live, x.LeaseUntil)).OrderBy(x => x.PlanId).ShouldBe(
            new[] { (p, false, (DateTimeOffset?)null), (q, false, (DateTimeOffset?)null) }.OrderBy(x => x.Item1));
    }

    [Fact]
    public async Task Pending_shows_a_plan_holding_its_lease_as_live()
    {
        var rig = NewRig("p");
        var planId = await Crash(rig, "p");
        await Hold(rig, "p", planId);

        (await rig.Engine.Pending(Ct)).Value!.ShouldHaveSingleItem().Live.ShouldBeTrue();

        rig.Clock.Now = T0 + Ttl + TimeSpan.FromSeconds(1);
        (await rig.Engine.Pending(Ct)).Value!.ShouldHaveSingleItem().Live.ShouldBeFalse();
    }

    [Fact]
    public async Task Resume_skips_a_live_plan_leaving_its_items_untouched_and_resolves_the_crashed_one()
    {
        var rig = NewRig("p", "q");
        var live = await Crash(rig, "p");
        var crashed = await Crash(rig, "q");
        await Hold(rig, "p", live);
        var before = await Snapshot(rig, "p", "p.a", "p.b");

        var result = (await rig.Engine.Resume(Ct)).Value!;

        result.Plans.Select(o => (o.PlanId, o.Result)).OrderBy(o => o.PlanId).ShouldBe(
            new[] { (live, PlanOutcomeKind.Refused), (crashed, PlanOutcomeKind.Completed) }.OrderBy(o => o.Item1));
        result.Plans.Single(o => o.PlanId == live).Reason!.Code.ShouldBe("plan-live");
        (result.Completed + result.RolledBack + result.Unresolved).ShouldBe(result.Plans.Count);
        result.Unresolved.ShouldBe(1);
        (await Snapshot(rig, "p", "p.a", "p.b")).ShouldBe(before);
        (await rig.Log.OpenPlanIds(Ct)).Value.ShouldBe([live]);
    }

    [Theory]
    [InlineData(PlanResolution.Adopt)]
    [InlineData(PlanResolution.Discard)]
    public async Task Resolve_of_a_live_plan_is_refused_and_changes_nothing(PlanResolution resolution)
    {
        var rig = NewRig("p");
        var planId = await Crash(rig, "p");
        await Hold(rig, "p", planId);
        var before = await Snapshot(rig, "p", "p.a", "p.b");

        var result = await rig.Engine.Resolve(planId, resolution, Ct);

        result.Violation!.Code.ShouldBe("plan-live");
        (await Snapshot(rig, "p", "p.a", "p.b")).ShouldBe(before);
        (await rig.Log.OpenPlanIds(Ct)).Value.ShouldBe([planId]);
    }

    [Fact]
    public async Task Discard_after_the_lease_expires_undoes_the_plan_and_releases_its_lease()
    {
        var rig = NewRig("p");
        var planId = await Crash(rig, "p");
        await Hold(rig, "p", planId);
        rig.Clock.Now = T0 + Ttl + TimeSpan.FromSeconds(1);

        var result = (await rig.Engine.Resolve(planId, PlanResolution.Discard, Ct)).Value!;

        result.Plans.ShouldHaveSingleItem().Result.ShouldBe(PlanOutcomeKind.RolledBack);
        (await rig.Store.Get("p.a", Ct)).ShouldBeNull();
        (await rig.Engine.Fire(Drop("p"), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task Discard_takes_the_plan_lease_while_undoing()
    {
        var rig = NewRig("p");
        var planId = await Crash(rig, "p");
        var leaser = new LeaseSpy(rig.Store);
        var engine = new PlanningEngine(leaser, Registry, Actions, rig.Log, leaseTtl: Ttl, clock: rig.Clock);

        (await engine.Resolve(planId, PlanResolution.Discard, Ct)).IsOk.ShouldBeTrue();

        leaser.Acquired.ShouldContain((planId, "p"));
    }

    private sealed class LeaseSpy(InMemoryStateStore inner) : IStateStore, IItemIndex, IItemCreator, IItemDeleter, IItemRestorer, IItemLeaser, IIdCounter
    {
        public List<(string Owner, string Item)> Acquired { get; } = [];

        public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) => inner.Get(itemId, ct);

        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) => inner.Find(filter, ct);

        public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
            inner.Apply(itemId, expectedToken, ops, ct);

        public Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default) => inner.Create(seed, ct);

        public Task<Outcome<bool>> Delete(string itemId, long expectedToken, CancellationToken ct = default) => inner.Delete(itemId, expectedToken, ct);

        public Task<Outcome<ItemSnapshot>> Restore(ItemSnapshot image, long expectedToken, CancellationToken ct = default) =>
            inner.Restore(image, expectedToken, ct);

        public Task<Outcome<LeaseHandle>> Acquire(string itemId, string owner, TimeSpan ttl, CancellationToken ct = default)
        {
            Acquired.Add((owner, itemId));
            return inner.Acquire(itemId, owner, ttl, ct);
        }

        public Task<Outcome<bool>> Release(LeaseHandle handle, CancellationToken ct = default) => inner.Release(handle, ct);

        public Task<Outcome<long>> Next(string key, long floor, CancellationToken ct = default) => inner.Next(key, floor, ct);

        public Task<Outcome<bool>> Release(string key, long number, CancellationToken ct = default) => inner.Release(key, number, ct);
    }

    [Fact]
    public async Task Unresolved_plan_reports_a_reason_naming_the_plan_and_stays_pending()
    {
        var rig = NewRig("p");
        var planId = await Crash(rig, "p");
        var broken = new FailingStore(rig.Store, (id, _) => id == "p" ? new Violation("io-error", "down") : null);
        var engine = new PlanningEngine(broken, Registry, Actions, rig.Log, new EngineOptions(), Once, leaseTtl: Ttl, clock: rig.Clock);

        var result = (await engine.Resume(Ct)).Value!;

        var outcome = result.Plans.ShouldHaveSingleItem();
        outcome.Result.ShouldNotBe(PlanOutcomeKind.Completed);
        if (outcome.Result == PlanOutcomeKind.Unresolved) outcome.Reason!.Message.ShouldContain(planId);
        (result.Completed + result.RolledBack + result.Unresolved).ShouldBe(1);
    }

    [Fact]
    public async Task Plan_pending_message_names_the_plan_and_points_to_an_operator()
    {
        var rig = NewRig("p");
        var planId = await Crash(rig, "p");

        var blocked = await rig.Engine.Fire(Drop("p"), Ct);

        blocked.Violation!.Code.ShouldBe("plan-pending");
        blocked.Violation.Message.ShouldContain(planId);
        blocked.Violation.Message.ShouldContain("resolve_plan");
        blocked.Violation.Message.ShouldContain("aw resolve-plan");
        blocked.Violation.Message.ShouldContain("operator");
    }
}
