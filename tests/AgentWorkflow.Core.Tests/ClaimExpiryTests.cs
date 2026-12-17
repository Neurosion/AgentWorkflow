using Shouldly;
namespace AgentWorkflow.Core.Tests;

// claim_next through WorkflowService over a product definition: claim routes come from the definition, the lease-expiry scan
// runs first, and a past-due lease counts as free. Lease handling stays in the workflow; the host only raises lease-expired.
public sealed class ClaimExpiryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public void Advance(TimeSpan by) => UtcNow += by;
    }

    // `working` can be claimed again (takeover once the lease is past due). Only the second workflow declares what expiry does.
    private const string NoExpiryAction = """
        roles: [dev]
        types:
          t:
            initial: ready
            states:
              ready:
                actions:
                  claim: {roles: dev, to: working, lease: PT1H}
              working:
                actions:
                  claim: {roles: dev, lease: PT1H}
                  finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              done: {}
        """;

    private const string WithExpiryAction = """
        roles: [dev]
        types:
          t:
            initial: ready
            states:
              ready:
                actions:
                  claim: {roles: dev, to: working, lease: PT1H}
              working:
                actions:
                  claim: {roles: dev, lease: PT1H}
                  expire: {roles: system, to: parked, on: lease-expired}
                  finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              parked: {}
              done: {}
        """;

    private static (WorkflowService Service, InMemoryStateStore Store, FakeClock Clock, CombinedDefinition Def) World(string yaml)
    {
        var clock = new FakeClock();
        var loaded = new ProductYamlLoader([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock),
            new EffectCommands(clock), new LeaseCommands(clock), new HierarchyCommands(), new ActivityCriteriaCommands(clock)]).LoadCombined(yaml);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var def = loaded.Value!;
        var store = new InMemoryStateStore();
        var engine = EngineRig.Create(store, def.Registry, def.Actions, new EngineOptions(LogClock: clock));
        var service = new WorkflowService(engine, store, new Dispatcher(engine, store), ClaimRoutes.For(def.Actions), def.Derived, store, clock);
        return (service, store, clock, def);
    }

    private static ItemSnapshot Ready(string id, long? priority = null)
    {
        var f = new Dictionary<string, object?> { [HierarchyFields.Type] = "t" };
        if (priority is not null) f[HierarchyFields.Priority] = priority;
        return new ItemSnapshot(id, "ready", f, 0);
    }

    [Fact]
    public void Routes_list_every_lease_taking_action_for_the_role_with_its_trigger()
    {
        var (_, _, _, def) = World(NoExpiryAction);

        var routes = ClaimRoutes.For(def.Actions)["dev"];

        routes.Select(r => r.State).ShouldBe(["ready", "working"]);
        routes.ShouldAllBe(r => r.Event == "submit" && (string?)r.Data!["trigger"] == "claim");
        ClaimRoutes.For(def.Actions).ContainsKey("system").ShouldBeFalse();
    }

    [Fact]
    public async Task A_past_due_lease_counts_as_free_when_the_workflow_has_no_lease_expired_action()
    {
        var (service, store, clock, _) = World(NoExpiryAction);
        store.Seed(Ready("a"));
        (await service.ClaimNext("dev", "alice", ct: Ct)).IsOk.ShouldBeTrue();

        // A live lease is not free for another agent.
        (await service.ClaimNext("dev", "bob", ct: Ct)).Violation!.Code.ShouldBe("no-ready-task");

        clock.Advance(TimeSpan.FromHours(2));
        var taken = await service.ClaimNext("dev", "bob", ct: Ct);

        taken.IsOk.ShouldBeTrue(taken.Violation?.Message);
        var item = (await store.Get("a", Ct))!;
        item.State.ShouldBe("working");
        item.Fields[LeaseFields.ClaimedBy].ShouldBe("bob");
    }

    [Fact]
    public async Task A_lease_expired_action_runs_before_the_claim()
    {
        var (service, store, clock, _) = World(WithExpiryAction);
        store.Seed(Ready("a"));
        (await service.ClaimNext("dev", "alice", ct: Ct)).IsOk.ShouldBeTrue();
        clock.Advance(TimeSpan.FromHours(2));

        var taken = await service.ClaimNext("dev", "bob", ct: Ct);

        taken.Violation!.Code.ShouldBe("no-ready-task"); // the item left `working` for `parked`; nothing is claimable
        (await store.Get("a", Ct))!.State.ShouldBe("parked");
    }

    [Fact]
    public async Task Naming_an_item_claims_that_one_or_nothing()
    {
        var (service, store, _, _) = World(NoExpiryAction);
        store.Seed(Ready("a", 1));
        store.Seed(Ready("b", 2));

        var named = await service.ClaimNext("dev", "bob", "b", Ct);

        named.IsOk.ShouldBeTrue(named.Violation?.Message);
        named.Value!.Item.Id.ShouldBe("b");
        (await store.Get("a", Ct))!.State.ShouldBe("ready");

        var missing = await service.ClaimNext("dev", "bob", "zzz", Ct);
        missing.Violation!.Code.ShouldBe("no-ready-task");
        (await store.Get("a", Ct))!.State.ShouldBe("ready");
    }
}
