using System.Globalization;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

public class LeaseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = now;
        public void Advance(TimeSpan by) => UtcNow += by;
    }

    private sealed class Buf : IWriteBuffer
    {
        public List<WriteOp> Ops { get; } = [];
        public void Add(WriteOp op) => Ops.Add(op);
    }

    private static readonly DateTimeOffset T0 = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static string Iso(DateTimeOffset t) => t.ToString("o", CultureInfo.InvariantCulture);

    private static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static ICommandRegistry Registry(FakeClock clock) =>
        CommandRegistry.Build([new BuiltIns(), new LeaseCommands(clock)]).Value!;

    private static ItemSnapshot Item(string state = "ready", string? owner = null, string? expires = null, string? assignee = null) =>
        new("i1", state, Dict((LeaseFields.ClaimedBy, owner), (LeaseFields.Expires, expires), (LeaseFields.Assignee, assignee)), 0);

    private static async Task<(Outcome<CommandResult> Result, List<WriteOp> Ops)> Run(
        FakeClock clock, string command, ItemSnapshot item, params (string, object?)[] inputs)
    {
        var buf = new Buf();
        var r = await Registry(clock).Invoke(command, new CommandContext(item, "x", Dict(inputs), buf), Ct);
        return (r, buf.Ops);
    }

    private static async Task<bool> Test(FakeClock clock, string command, ItemSnapshot item, params (string, object?)[] inputs)
    {
        var (r, _) = await Run(clock, command, item, inputs);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return (bool)r.Value!.Value!;
    }

    // ---- unit ----

    [Theory]
    [InlineData("30m", 30 * 60_000L)]
    [InlineData("1h", 3_600_000L)]
    [InlineData("90s", 90_000L)]
    [InlineData("500ms", 500L)]
    public async Task Take_SetsOwnerAndExpiry(string duration, long ms)
    {
        var clock = new FakeClock(T0);
        var (r, ops) = await Run(clock, "lease-take", Item(), ("claimed-by", "alice"), ("duration", duration));
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        ops.ShouldBe([new SetField(LeaseFields.ClaimedBy, "alice"), new SetField(LeaseFields.Expires, Iso(T0.AddMilliseconds(ms)))]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("30")]
    [InlineData("m")]
    [InlineData("0s")]
    [InlineData("-5m")]
    [InlineData("1.5h")]
    [InlineData("5d")]
    [InlineData("abc")]
    public async Task Take_BadDuration_Violation(string duration)
    {
        var (r, ops) = await Run(new FakeClock(T0), "lease-take", Item(), ("claimed-by", "alice"), ("duration", duration));
        r.Violation!.Code.ShouldBe("invalid-duration");
        ops.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("lease-take")]
    [InlineData("lease-free")]
    [InlineData("lease-claimed-by")]
    [InlineData("assigned-to")]
    [InlineData("assign")]
    public async Task MissingInput_Violation(string command)
    {
        var (r, _) = await Run(new FakeClock(T0), command, Item());
        r.Violation!.Code.ShouldBe("missing-input");
    }

    [Fact]
    public async Task Take_MissingDuration_Violation()
    {
        var (r, _) = await Run(new FakeClock(T0), "lease-take", Item(), ("claimed-by", "alice"));
        r.Violation!.Code.ShouldBe("missing-input");
    }

    [Fact]
    public async Task Release_ClearsBothFields()
    {
        var (r, ops) = await Run(new FakeClock(T0), "lease-release", Item(owner: "a", expires: Iso(T0)));
        r.IsOk.ShouldBeTrue();
        ops.ShouldBe([new SetField(LeaseFields.ClaimedBy, null), new SetField(LeaseFields.Expires, null)]);
    }

    [Fact]
    public async Task Free_NoLease_True()
    {
        (await Test(new FakeClock(T0), "lease-free", Item(), ("actor", "bob"))).ShouldBeTrue();
    }

    [Fact]
    public async Task Free_LiveForeignLease_False_Own_True_ExpiredAny_True()
    {
        var clock = new FakeClock(T0);
        var item = Item(owner: "alice", expires: Iso(T0.AddMinutes(10)));
        (await Test(clock, "lease-free", item, ("actor", "bob"))).ShouldBeFalse();
        (await Test(clock, "lease-free", item, ("actor", "alice"))).ShouldBeTrue();
        clock.Advance(TimeSpan.FromMinutes(10));
        (await Test(clock, "lease-free", item, ("actor", "bob"))).ShouldBeTrue();
        (await Test(clock, "lease-free", item, ("actor", "alice"))).ShouldBeTrue();
    }

    [Fact]
    public async Task Expired_Boundary_IsInclusive()
    {
        var clock = new FakeClock(T0);
        var item = Item(owner: "alice", expires: Iso(T0.AddMinutes(1)));
        (await Test(clock, "lease-expired", item)).ShouldBeFalse();
        clock.Advance(TimeSpan.FromMinutes(1));
        (await Test(clock, "lease-expired", item)).ShouldBeTrue();
    }

    [Fact]
    public async Task Expired_NoLease_False()
    {
        (await Test(new FakeClock(T0), "lease-expired", Item())).ShouldBeFalse();
    }

    [Fact]
    public async Task OwnedBy_RequiresOwnerAndLive()
    {
        var clock = new FakeClock(T0);
        var item = Item(owner: "alice", expires: Iso(T0.AddMinutes(1)));
        (await Test(clock, "lease-claimed-by", item, ("actor", "alice"))).ShouldBeTrue();
        (await Test(clock, "lease-claimed-by", item, ("actor", "bob"))).ShouldBeFalse();
        (await Test(clock, "lease-claimed-by", Item(), ("actor", "alice"))).ShouldBeFalse();
        clock.Advance(TimeSpan.FromMinutes(2));
        (await Test(clock, "lease-claimed-by", item, ("actor", "alice"))).ShouldBeFalse();
    }

    [Theory]
    [InlineData("lease-free")]
    [InlineData("lease-expired")]
    [InlineData("lease-claimed-by")]
    public async Task MalformedExpiry_Violation(string command)
    {
        var (r, _) = await Run(new FakeClock(T0), command, Item(owner: "alice", expires: "next tuesday"), ("actor", "alice"));
        r.Violation!.Code.ShouldBe("malformed-lease");
    }

    [Fact]
    public async Task Assign_SetsAndBlankClears()
    {
        var clock = new FakeClock(T0);
        (await Run(clock, "assign", Item(), ("assignee", "carol"))).Ops.ShouldBe([new SetField(LeaseFields.Assignee, "carol")]);
        (await Run(clock, "assign", Item(assignee: "carol"), ("assignee", "  "))).Ops.ShouldBe([new SetField(LeaseFields.Assignee, null)]);
    }

    [Fact]
    public async Task Unassign_ClearsThePinAndNothingElse()
    {
        var clock = new FakeClock(T0);
        (await Run(clock, "unassign", Item(owner: "bob", expires: T0.AddHours(1).ToString("o"), assignee: "carol"))).Ops.ShouldBe([new SetField(LeaseFields.Assignee, null)]);
    }

    [Fact]
    public async Task AssignedTo_MatchOrUnset()
    {
        var clock = new FakeClock(T0);
        (await Test(clock, "assigned-to", Item(assignee: "carol"), ("actor", "carol"))).ShouldBeTrue();
        (await Test(clock, "assigned-to", Item(assignee: "carol"), ("actor", "bob"))).ShouldBeFalse();
        (await Test(clock, "assigned-to", Item(), ("actor", "bob"))).ShouldBeTrue();
    }

    // ---- scenarios: YAML loader + engine + in-memory store ----

    private const string Yaml = """
        initial: ready
        states: [ready, in-progress, done]
        actions:
          - name: claim
            from: ready
            on: { event: submit, data: { trigger: claim } }
            roles: [dev]
            if: { command: lease-free, inputs: { actor: "$actor" } }
            do:
              - { command: lease-take, inputs: { claimed-by: "$actor", duration: 30m } }
              - { command: transition, inputs: { to: in-progress } }
          - name: expire
            from: in-progress
            on: { event: lease-expired }
            roles: [system]
            if: { command: lease-expired }
            do:
              - { command: lease-release }
              - { command: transition, inputs: { to: ready } }
          - name: release
            from: in-progress
            on: { event: submit, data: { trigger: release } }
            roles: [dev]
            if: { command: lease-claimed-by, inputs: { actor: "$actor" } }
            do:
              - { command: lease-release }
              - { command: transition, inputs: { to: ready } }
          - name: assign
            from: ready
            on: { event: submit, data: { trigger: assign } }
            roles: [lead]
            do:
              - { command: assign, inputs: { assignee: "$assignee" } }
          - name: claim-assigned
            from: ready
            on: { event: submit, data: { trigger: claim-assigned } }
            roles: [dev]
            if: { command: assigned-to, inputs: { actor: "$actor" } }
            do:
              - { command: transition, inputs: { to: in-progress } }
        """;

    private sealed record World(PlanningEngine Engine, InMemoryStateStore Store, FakeClock Clock);

    private static World Setup(ItemSnapshot item)
    {
        var clock = new FakeClock(T0);
        var loaded = new YamlDefinitionLoader([new LeaseCommands(clock)]).Load(Yaml);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Message);
        var store = new InMemoryStateStore();
        store.Seed(item);
        return new World(EngineRig.Create(store, loaded.Value!.Registry, loaded.Value.Actions), store, clock);
    }

    private static Event Claim(string actor) => new("submit", "i1", "dev", Dict(("trigger", "claim"), ("actor", actor)));

    private static Event Expiry() => new("lease-expired", "i1", "system", Dict());

    private static async Task<ItemSnapshot> Snap(World w) => (await w.Store.Get("i1", Ct))!;

    [Fact]
    public async Task Scenario_Claim_TakesLeaseAndMovesToInProgress()
    {
        var w = Setup(Item());
        var r = await w.Engine.Fire(Claim("alice"), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["claim"]);
        var s = await Snap(w);
        s.State.ShouldBe("in-progress");
        s.Fields[LeaseFields.ClaimedBy].ShouldBe("alice");
        s.Fields[LeaseFields.Expires].ShouldBe(Iso(T0.AddMinutes(30)));
    }

    [Fact]
    public async Task Scenario_SecondActorDeniedWhileLive_AllowedAfterExpiry()
    {
        var w = Setup(Item(owner: "alice", expires: Iso(T0.AddMinutes(30))));
        var denied = await w.Engine.Fire(Claim("bob"), Ct);
        denied.IsOk.ShouldBeFalse();
        (await Snap(w)).State.ShouldBe("ready");

        w.Clock.Advance(TimeSpan.FromMinutes(31));
        var allowed = await w.Engine.Fire(Claim("bob"), Ct);
        allowed.IsOk.ShouldBeTrue(allowed.Violation?.Message);
        var s = await Snap(w);
        s.State.ShouldBe("in-progress");
        s.Fields[LeaseFields.ClaimedBy].ShouldBe("bob");
    }

    [Fact]
    public async Task Scenario_OwnLease_ReclaimableLiveAndExpired()
    {
        var live = Setup(Item(owner: "alice", expires: Iso(T0.AddMinutes(30))));
        (await live.Engine.Fire(Claim("alice"), Ct)).IsOk.ShouldBeTrue();

        var expired = Setup(Item(owner: "alice", expires: Iso(T0.AddMinutes(30))));
        expired.Clock.Advance(TimeSpan.FromHours(1));
        var r = await expired.Engine.Fire(Claim("alice"), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (await Snap(expired)).Fields[LeaseFields.Expires].ShouldBe(Iso(T0.AddHours(1).AddMinutes(30)));
    }

    [Fact]
    public async Task Scenario_Expiry_ExpiresLeaseBackToReady()
    {
        var w = Setup(Item());
        (await w.Engine.Fire(Claim("alice"), Ct)).IsOk.ShouldBeTrue();

        w.Clock.Advance(TimeSpan.FromMinutes(29));
        var early = await w.Engine.Fire(Expiry(), Ct);
        early.IsOk.ShouldBeFalse();
        (await Snap(w)).State.ShouldBe("in-progress");

        w.Clock.Advance(TimeSpan.FromMinutes(1));
        var late = await w.Engine.Fire(Expiry(), Ct);
        late.IsOk.ShouldBeTrue(late.Violation?.Message);
        late.Value!.Applied.ShouldBe(["expire"]);
        var s = await Snap(w);
        s.State.ShouldBe("ready");
        s.Fields[LeaseFields.ClaimedBy].ShouldBeNull();
        s.Fields[LeaseFields.Expires].ShouldBeNull();
    }

    [Fact]
    public async Task Scenario_Release_OwnerOnly()
    {
        var w = Setup(Item());
        (await w.Engine.Fire(Claim("alice"), Ct)).IsOk.ShouldBeTrue();
        Event Release(string actor) => new("submit", "i1", "dev", Dict(("trigger", "release"), ("actor", actor)));

        (await w.Engine.Fire(Release("bob"), Ct)).IsOk.ShouldBeFalse();
        (await Snap(w)).State.ShouldBe("in-progress");

        var r = await w.Engine.Fire(Release("alice"), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        var s = await Snap(w);
        s.State.ShouldBe("ready");
        s.Fields[LeaseFields.ClaimedBy].ShouldBeNull();
        s.Fields[LeaseFields.Expires].ShouldBeNull();

        (await w.Engine.Fire(Claim("bob"), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task Scenario_Assign_ThenAssignedToGatesClaim()
    {
        var w = Setup(Item());
        var assign = await w.Engine.Fire(new Event("submit", "i1", "lead", Dict(("trigger", "assign"), ("assignee", "carol"))), Ct);
        assign.IsOk.ShouldBeTrue(assign.Violation?.Message);
        (await Snap(w)).Fields[LeaseFields.Assignee].ShouldBe("carol");

        Event ClaimAssigned(string actor) => new("submit", "i1", "dev", Dict(("trigger", "claim-assigned"), ("actor", actor)));
        (await w.Engine.Fire(ClaimAssigned("bob"), Ct)).IsOk.ShouldBeFalse();
        (await w.Engine.Fire(ClaimAssigned("carol"), Ct)).IsOk.ShouldBeTrue();
        (await Snap(w)).State.ShouldBe("in-progress");
    }

    [Fact]
    public async Task Scenario_Unassign_BlankClears()
    {
        var w = Setup(Item(assignee: "carol"));
        var r = await w.Engine.Fire(new Event("submit", "i1", "lead", Dict(("trigger", "assign"), ("assignee", ""))), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (await Snap(w)).Fields[LeaseFields.Assignee].ShouldBeNull();
    }
}
