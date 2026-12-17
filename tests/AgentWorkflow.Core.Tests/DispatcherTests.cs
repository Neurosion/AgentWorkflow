using System.Globalization;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

public abstract class DispatcherContract : HierarchyHarness
{
    private static ClaimRequest Claim(string actor = "alice", string state = "ready") => new("dev", actor, state);

    private static string Iso(DateTimeOffset t) => t.ToString("o", CultureInfo.InvariantCulture);

    // ---- (5) ClaimNext ----

    [Fact]
    public async Task Claims_lowest_priority_first_unset_last_then_id()
    {
        var rig = NewRig();
        await Seed(rig.Store, "a-none", "ready");
        await Seed(rig.Store, "b-p5", "ready", F((HierarchyFields.Priority, 5L)));
        await Seed(rig.Store, "c-p1", "ready", F((HierarchyFields.Priority, 1L)));
        await Seed(rig.Store, "d-p1half", "ready", F((HierarchyFields.Priority, 1.5)));
        await Seed(rig.Store, "e-p1", "ready", F((HierarchyFields.Priority, 1.0)));

        var order = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var r = await rig.Dispatcher.ClaimNext(Claim(), Ct);
            r.IsOk.ShouldBeTrue(r.Violation?.Message);
            order.Add(r.Value!.Item.Id);
        }
        order.ShouldBe(["c-p1", "e-p1", "d-p1half", "b-p5", "a-none"]);
        (await rig.Dispatcher.ClaimNext(Claim(), Ct)).Violation!.Code.ShouldBe("no-ready-task");
    }

    [Fact]
    public async Task Claims_a_child_in_its_top_level_parents_priority_order_ignoring_its_own()
    {
        var rig = NewRig();
        await Seed(rig.Store, "S1", "open", F((HierarchyFields.Priority, 1L)));
        await Seed(rig.Store, "S2", "open", F((HierarchyFields.Priority, 2L)));
        await Seed(rig.Store, "S3", "open");
        await Seed(rig.Store, "t-of-s3", "ready", Parent("S3", (HierarchyFields.Priority, 0L)));
        await Seed(rig.Store, "t-of-s2", "ready", Parent("S2", (HierarchyFields.Priority, 0L)));
        await Seed(rig.Store, "t-of-s1", "ready", Parent("S1", (HierarchyFields.Priority, 9L)));

        var order = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var r = await rig.Dispatcher.ClaimNext(Claim(), Ct);
            r.IsOk.ShouldBeTrue(r.Violation?.Message);
            order.Add(r.Value!.Item.Id);
        }

        order.ShouldBe(["t-of-s1", "t-of-s2", "t-of-s3"]);
    }

    private static ClaimRequest TwoRoutes(string actor = "alice", string? itemId = null) =>
        new("dev", actor, [new ClaimRoute("ready", "claim"), new ClaimRoute("gated", "claim")], itemId);

    [Fact]
    public async Task Routes_form_one_queue_so_a_later_routes_ranked_child_beats_an_earlier_routes_unranked_item()
    {
        var rig = NewRig();
        await Seed(rig.Store, "S1", "open", F((HierarchyFields.Priority, 1L)));
        await Seed(rig.Store, "x-unranked", "ready");
        await Seed(rig.Store, "y-child", "gated", Parent("S1"));

        var order = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var r = await rig.Dispatcher.ClaimNext(TwoRoutes(), Ct);
            r.IsOk.ShouldBeTrue(r.Violation?.Message);
            order.Add(r.Value!.Item.Id);
        }

        order.ShouldBe(["y-child", "x-unranked"]);
    }

    [Fact]
    public async Task A_named_item_in_a_later_route_is_claimed_and_one_in_no_route_is_not()
    {
        var rig = NewRig();
        await Seed(rig.Store, "S1", "open");
        await Seed(rig.Store, "y-child", "gated", Parent("S1"));
        await Seed(rig.Store, "busy", "done");

        (await rig.Dispatcher.ClaimNext(TwoRoutes(itemId: "busy"), Ct)).Violation!.Code.ShouldBe("no-ready-task");
        (await rig.Dispatcher.ClaimNext(TwoRoutes(itemId: "y-child"), Ct)).IsOk.ShouldBeTrue();
        (await StateOf(rig, "busy")).ShouldBe("done");
    }

    [Fact]
    public async Task No_routes_means_no_candidates()
    {
        var rig = NewRig();
        await Seed(rig.Store, "t1", "ready");

        var r = await rig.Dispatcher.ClaimNext(new ClaimRequest("dev", "alice", []), Ct);

        r.Violation!.Code.ShouldBe("no-ready-task");
        (await StateOf(rig, "t1")).ShouldBe("ready");
    }

    [Fact]
    public async Task The_actor_renews_the_item_it_holds_before_taking_a_ranked_one()
    {
        var rig = NewRig();
        await Seed(rig.Store, "held", "ready", F((LeaseFields.ClaimedBy, "alice"), (LeaseFields.Expires, Iso(DateTimeOffset.UtcNow.AddHours(1)))));
        await Seed(rig.Store, "ranked", "ready", F((HierarchyFields.Priority, 1L)));

        var r = await rig.Dispatcher.ClaimNext(Claim(), Ct);

        r.Value!.Item.Id.ShouldBe("held");
        (await StateOf(rig, "ranked")).ShouldBe("ready");
    }

    [Fact]
    public async Task A_named_item_is_the_only_candidate_and_event_data_reaches_the_event()
    {
        var rig = NewRig();
        await Seed(rig.Store, "a", "ready", F((HierarchyFields.Priority, 1L)));
        await Seed(rig.Store, "b", "ready", F((HierarchyFields.Priority, 2L)));

        var r = await rig.Dispatcher.ClaimNext(Claim() with { ItemId = "b", Routes = [Claim().Routes[0] with { Data = new Dictionary<string, object?> { ["trigger"] = "claim" } }] }, Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Item.Id.ShouldBe("b");
        (await rig.Store.Get("a", Ct))!.State.ShouldBe("ready");
        (await rig.Dispatcher.ClaimNext(Claim() with { ItemId = "zzz" }, Ct)).Violation!.Code.ShouldBe("no-ready-task");
    }

    [Fact]
    public async Task Claim_result_carries_pre_claim_item_and_fire_result_and_takes_lease()
    {
        var rig = NewRig();
        await Seed(rig.Store, "t1", "ready");
        var r = await rig.Dispatcher.ClaimNext(Claim("alice"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Item.Id.ShouldBe("t1");
        r.Value.Result.Applied.ShouldBe(["claim"]);
        var after = (await rig.Store.Get("t1", Ct))!;
        after.State.ShouldBe("claimed");
        after.Fields[LeaseFields.ClaimedBy].ShouldBe("alice");
        after.Fields[LeaseFields.Expires].ShouldBe(Iso(T0.AddMinutes(30)));
    }

    [Fact]
    public async Task Skips_items_with_unsatisfied_deps_and_returns_next()
    {
        var rig = NewRig();
        await Seed(rig.Store, "dep", "claimed");
        await Seed(rig.Store, "first", "ready", F((HierarchyFields.Priority, 1L), (HierarchyFields.BlockedBy, new List<object?> { "dep" })));
        await Seed(rig.Store, "second", "ready", F((HierarchyFields.Priority, 2L)));

        var r = await rig.Dispatcher.ClaimNext(Claim(), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Item.Id.ShouldBe("second");
        (await StateOf(rig, "first")).ShouldBe("ready");
    }

    [Fact]
    public async Task Dependency_unblocks_after_it_is_done()
    {
        var rig = NewRig();
        await Seed(rig.Store, "dep", "claimed");
        await Seed(rig.Store, "w", "ready", F((HierarchyFields.BlockedBy, new List<object?> { "dep" })));
        (await rig.Dispatcher.ClaimNext(Claim(), Ct)).Violation!.Code.ShouldBe("no-ready-task");

        (await rig.Engine.Fire(new Event("submit", "dep", "dev", F(("trigger", "finish"))), Ct)).IsOk.ShouldBeTrue();
        var r = await rig.Dispatcher.ClaimNext(Claim(), Ct);
        r.Value!.Item.Id.ShouldBe("w");
    }

    [Fact]
    public async Task No_ready_task_message_lists_each_candidate_with_reason()
    {
        var rig = NewRig();
        await Seed(rig.Store, "dep", "claimed");
        await Seed(rig.Store, "x1", "ready", F((HierarchyFields.BlockedBy, new List<object?> { "dep" })));
        await Seed(rig.Store, "x2", "ready", F((HierarchyFields.BlockedBy, new List<object?> { "dep" })));

        var r = await rig.Dispatcher.ClaimNext(Claim(), Ct);

        r.Violation!.Code.ShouldBe("no-ready-task");
        r.Violation.Message.ShouldContain("x1: guard-failed");
        r.Violation.Message.ShouldContain("x2: guard-failed");
    }

    [Fact]
    public async Task No_ready_task_when_nothing_in_claim_state()
    {
        var rig = NewRig();
        await Seed(rig.Store, "busy", "claimed");
        var r = await rig.Dispatcher.ClaimNext(Claim(), Ct);
        r.Violation!.Code.ShouldBe("no-ready-task");
        r.Violation.Message.ShouldContain("ready");
    }

    [Fact]
    public async Task Role_denied_candidates_are_skipped_and_listed()
    {
        var rig = NewRig();
        await Seed(rig.Store, "t1", "ready");
        var r = await rig.Dispatcher.ClaimNext(new ClaimRequest("reviewer", "bob", "ready"), Ct);
        r.Violation!.Code.ShouldBe("no-ready-task");
        r.Violation.Message.ShouldContain("t1: role-denied");
    }

    [Fact]
    public async Task Other_violation_is_returned_at_once()
    {
        var rig = NewRig();
        await Seed(rig.Store, "a", "ready", F((HierarchyFields.Priority, 1L), (HierarchyFields.BlockedBy, new List<object?> { "ghost" })));
        await Seed(rig.Store, "b", "ready", F((HierarchyFields.Priority, 2L)));

        var r = await rig.Dispatcher.ClaimNext(Claim(), Ct);

        r.Violation!.Code.ShouldBe("unknown-dependency");
        (await StateOf(rig, "b")).ShouldBe("ready");
    }

    [Fact]
    public async Task Parent_gate_candidates_are_skipped_in_claim_next()
    {
        var rig = NewRig();
        await Seed(rig.Store, "p", "done");
        await Seed(rig.Store, "kid", "gated", Parent("p"));
        var r = await rig.Dispatcher.ClaimNext(Claim(state: "gated"), Ct);
        r.Violation!.Code.ShouldBe("no-ready-task");
        r.Violation.Message.ShouldContain("kid: parent-state");
    }

    [Fact]
    public async Task Two_competing_claims_on_one_item_exactly_one_wins()
    {
        var rig = NewRig();
        for (var round = 0; round < 10; round++)
        {
            var id = $"t{round}";
            await Seed(rig.Store, id, "ready");

            var results = await Task.WhenAll(
                Task.Run(() => rig.Dispatcher.ClaimNext(Claim("alice"), Ct), Ct),
                Task.Run(() => rig.Dispatcher.ClaimNext(Claim("bob"), Ct), Ct));

            results.Count(r => r.IsOk).ShouldBe(1, $"round {round}");
            results.Single(r => !r.IsOk).Violation!.Code.ShouldBe("no-ready-task");

            var item = (await rig.Store.Get(id, Ct))!;
            item.State.ShouldBe("claimed");
            item.Fields[LeaseFields.ClaimedBy].ShouldBe(results[0].IsOk ? "alice" : "bob");
        }
    }

    [Fact]
    public async Task Competing_claims_over_two_items_each_get_one()
    {
        var rig = NewRig();
        await Seed(rig.Store, "t1", "ready");
        await Seed(rig.Store, "t2", "ready");

        var results = await Task.WhenAll(
            Task.Run(() => rig.Dispatcher.ClaimNext(Claim("alice"), Ct), Ct),
            Task.Run(() => rig.Dispatcher.ClaimNext(Claim("bob"), Ct), Ct));

        results.ShouldAllBe(r => r.IsOk);
        results.Select(r => r.Value!.Item.Id).Order().ShouldBe(["t1", "t2"]);
    }

    // ---- (6) ExpireLeases ----

    [Fact]
    public async Task Expiry_fires_only_for_expired_leases_and_returns_them_to_ready()
    {
        var rig = NewRig();
        await Seed(rig.Store, "old", "ready", F((HierarchyFields.Priority, 1L)));
        await Seed(rig.Store, "new", "ready", F((HierarchyFields.Priority, 2L)));
        (await rig.Dispatcher.ClaimNext(Claim("alice"), Ct)).Value!.Item.Id.ShouldBe("old");
        Clock.Advance(TimeSpan.FromMinutes(20));
        (await rig.Dispatcher.ClaimNext(Claim("bob"), Ct)).Value!.Item.Id.ShouldBe("new");
        Clock.Advance(TimeSpan.FromMinutes(15));

        var expiry = await rig.Dispatcher.ExpireLeases(ct: Ct);

        expiry.Fired.ShouldBe(["old"]);
        expiry.Failures.ShouldBeEmpty();
        var old = (await rig.Store.Get("old", Ct))!;
        old.State.ShouldBe("ready");
        old.Fields.GetValueOrDefault(LeaseFields.ClaimedBy).ShouldBeNull();
        old.Fields.GetValueOrDefault(LeaseFields.Expires).ShouldBeNull();
        var fresh = (await rig.Store.Get("new", Ct))!;
        fresh.State.ShouldBe("claimed");
        fresh.Fields[LeaseFields.ClaimedBy].ShouldBe("bob");
    }

    [Fact]
    public async Task Expiry_with_nothing_expired_changes_nothing()
    {
        var rig = NewRig();
        await Seed(rig.Store, "t1", "ready");
        (await rig.Dispatcher.ClaimNext(Claim(), Ct)).IsOk.ShouldBeTrue();
        Clock.Advance(TimeSpan.FromMinutes(5));
        var before = await rig.Store.Get("t1", Ct);

        var expiry = await rig.Dispatcher.ExpireLeases(ct: Ct);

        expiry.Fired.ShouldBeEmpty();
        expiry.Failures.ShouldBeEmpty();
        (await rig.Store.Get("t1", Ct))!.Token.ShouldBe(before!.Token);
    }

    [Fact]
    public async Task Expired_item_can_be_claimed_again_after_expiry()
    {
        var rig = NewRig();
        await Seed(rig.Store, "t1", "ready");
        (await rig.Dispatcher.ClaimNext(Claim("alice"), Ct)).IsOk.ShouldBeTrue();
        Clock.Advance(TimeSpan.FromMinutes(31));
        (await rig.Dispatcher.ExpireLeases(ct: Ct)).Fired.ShouldBe(["t1"]);

        var again = await rig.Dispatcher.ClaimNext(Claim("bob"), Ct);

        again.IsOk.ShouldBeTrue(again.Violation?.Message);
        (await rig.Store.Get("t1", Ct))!.Fields[LeaseFields.ClaimedBy].ShouldBe("bob");
    }

    [Fact]
    public async Task Expiry_ignores_leases_in_states_with_no_lease_expired_action()
    {
        var rig = NewRig();
        await Seed(rig.Store, "odd", "open", F((LeaseFields.Expires, Iso(T0.AddHours(-1)))));
        var expiry = await rig.Dispatcher.ExpireLeases(ct: Ct);
        expiry.Fired.ShouldBeEmpty();
        expiry.Failures.ShouldBeEmpty();
    }

    // AGENTWF-US-271: a store answers a presence filter from its index (one Obsidian eval) where a listing pages the whole store.
    [Fact]
    public async Task Expiry_asks_the_index_only_for_items_holding_a_lease()
    {
        var rig = NewRig();
        await Seed(rig.Store, "free", "ready");
        await Seed(rig.Store, "held", "claimed", F((LeaseFields.ClaimedBy, "x"), (LeaseFields.Expires, Iso(T0.AddMinutes(-1)))));
        var index = new Recording(rig.Index);

        var expiry = await new Dispatcher(rig.Engine, index).ExpireLeases(ct: Ct);

        expiry.Fired.ShouldBe(["held"]);
        index.Filters.ShouldHaveSingleItem().Present.ShouldBe([LeaseFields.Expires]);
    }

    private sealed class Recording(IItemIndex inner) : IItemIndex
    {
        public List<ItemFilter> Filters { get; } = [];

        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default)
        {
            Filters.Add(filter);
            return inner.Find(filter, ct);
        }
    }

    [Fact]
    public async Task Expiry_reports_failures_and_keeps_going()
    {
        var rig = NewRig();
        await Seed(rig.Store, "a-bad", "claimed", F((LeaseFields.Expires, "not-a-time")));
        await Seed(rig.Store, "b-good", "claimed", F((LeaseFields.ClaimedBy, "x"), (LeaseFields.Expires, Iso(T0.AddMinutes(-1)))));

        var expiry = await rig.Dispatcher.ExpireLeases(ct: Ct);

        expiry.Fired.ShouldBe(["b-good"]);
        expiry.Failures.Count.ShouldBe(1);
        expiry.Failures[0].ItemId.ShouldBe("a-bad");
        expiry.Failures[0].Violation.Code.ShouldBe("malformed-lease");
        (await StateOf(rig, "a-bad")).ShouldBe("claimed");
        (await StateOf(rig, "b-good")).ShouldBe("ready");
    }
}

public sealed class InMemoryDispatcherTests : DispatcherContract
{
    protected override IStateStore CreateStore() => new InMemoryStateStore();

    protected override Task Seed(IStateStore store, string id, string state, Dictionary<string, object?>? fields = null)
    {
        ((InMemoryStateStore)store).Seed(new ItemSnapshot(id, state, fields ?? [], 0));
        return Task.CompletedTask;
    }
}

public sealed class FileDispatcherTests : DispatcherContract, IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ue-disp-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    protected override IStateStore CreateStore() => new FileStateStore(_dir);

    protected override async Task Seed(IStateStore store, string id, string state, Dictionary<string, object?>? fields = null) =>
        (await ((FileStateStore)store).Seed(new ItemSnapshot(id, state, fields ?? [], 0), Ct)).IsOk.ShouldBeTrue();
}
