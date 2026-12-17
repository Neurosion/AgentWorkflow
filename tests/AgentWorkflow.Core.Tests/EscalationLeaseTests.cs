using Shouldly;
namespace AgentWorkflow.Core.Tests;

// US-336: an escalation releases the holder's lease as the item parks, so the producer can claim after the human answers.
// An ask keeps the lease through resume, and in awaiting-decision only the holder can release it.
// Every row runs against both product samples with the real guards; the log is seeded at the bounce cap so the escalation is open.
public sealed class EscalationLeaseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static readonly string[] Samples = ["agentworkflow.workflow.yaml", "agentworkflow.dogfood.workflow.yaml"];

    // sample, type, review state, role that claims and reviews, state the escalation returns to.
    public static IEnumerable<TheoryDataRow<string, string, string, string, string>> Escalations() =>
        from sample in Samples
        from row in new (string Type, string State, string Role, string Back)[]
        {
            ("story", "definition-review", "spec-reviewer", "backlog"),
            ("story", "design-review", "spec-reviewer", "defined"),
            ("story", "plan-review", "spec-reviewer", "architected"),
            ("spike", "in-review", "spec-reviewer", "backlog"),
            ("task", "in-review", "code-reviewer", "backlog"),
            ("code-review", "pending", "code-reviewer", "changes-requested"),
            ("security-review", "pending", "security-reviewer", "changes-requested"),
        }
        select new TheoryDataRow<string, string, string, string, string>(sample, row.Type, row.State, row.Role, row.Back);

    public static IEnumerable<TheoryDataRow<string, string, string, string>> Parks() =>
        Escalations().Select(r => new TheoryDataRow<string, string, string, string>(r.Data.Item1, r.Data.Item2, r.Data.Item3, r.Data.Item4));

    private static readonly Dictionary<string, object?> Ask = D(("items", new List<object?> { D(("type", "decision"), ("title", "q")) }));

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(string sample, string type, string state, int entries)
    {
        var clock = new FixedClock();
        var def = ProductSamplesTests.Load(sample).Value!;
        var store = new InMemoryStateStore();
        // A code or security review counts its send-backs; every other review state counts its own entries.
        var counted = type is "code-review" or "security-review" ? "changes-requested" : state;
        var log = (IReadOnlyList<object?>)TransitionLog.Encode(new TransitionLog(
            [.. Enumerable.Repeat(new LogEntry("bounce", "x", counted, "r", 1), entries)]))!;
        var fields = D((HierarchyFields.Type, type), ("log", log));
        if (type is "code-review" or "security-review")
        {
            store.Seed(new ItemSnapshot("S-1", "in-review", D((HierarchyFields.Type, "story")), 0));
            fields[HierarchyFields.Parent] = "S-1";
        }
        store.Seed(new ItemSnapshot("X-1", state, fields, 0));
        return (EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(clock)), store);
    }

    private static Task<Outcome<FireResult>> Fire(PlanningEngine engine, string trigger, string role, string actor, object? output = null) =>
        engine.Fire(new Event("submit", "X-1", role, D(("trigger", trigger), ("actor", actor), ("output", output ?? (trigger == "release" ? new Dictionary<string, object?>() : null)))), Ct);

    private static async Task<ItemSnapshot> Item(InMemoryStateStore store) => (await store.Get("X-1", Ct))!;

    // The human answers the decision the park filed; the engine fires `resume` on the parked item itself (child-settled).
    private static async Task Answer(PlanningEngine engine, InMemoryStateStore store)
    {
        var decision = (await store.Find(new ItemFilter(Fields: D((HierarchyFields.Type, "decision"))), Ct)).Single();
        var answered = await engine.Fire(new Event("submit", decision.Id, "human", D(("trigger", "answer"), ("actor", "h"), ("output", D(("answer", "ok"))))), Ct);
        answered.IsOk.ShouldBeTrue($"{answered.Violation?.Code}: {answered.Violation?.Message}");
    }

    private static async Task Park(PlanningEngine engine, string trigger, string role, string actor)
    {
        (await Fire(engine, "claim", role, actor)).IsOk.ShouldBeTrue();
        var parked = await Fire(engine, trigger, role, actor, Ask);
        parked.IsOk.ShouldBeTrue($"{parked.Violation?.Code}: {parked.Violation?.Message}");
    }

    [Theory]
    [MemberData(nameof(Escalations))]
    public async Task An_escalation_releases_the_lease_as_the_item_parks_and_the_resumed_item_is_unleased(string sample, string type, string state, string role, string back)
    {
        var (engine, store) = World(sample, type, state, 3);

        await Park(engine, "escalated", role, "a");

        var parked = await Item(store);
        parked.State.ShouldBe("awaiting-decision");
        parked.Fields.GetValueOrDefault(LeaseFields.ClaimedBy).ShouldBeNull();
        await Answer(engine, store);
        var after = await Item(store);
        after.State.ShouldBe(back);
        after.Fields.GetValueOrDefault(LeaseFields.ClaimedBy).ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(Parks))]
    public async Task An_ask_keeps_the_lease_through_resume(string sample, string type, string state, string role)
    {
        var (engine, store) = World(sample, type, state, 0);

        await Park(engine, "ask", role, "a");

        (await Item(store)).Fields[LeaseFields.ClaimedBy].ShouldBe("a");
        await Answer(engine, store);
        var after = await Item(store);
        after.State.ShouldBe(state);
        after.Fields[LeaseFields.ClaimedBy].ShouldBe("a");
    }

    [Theory]
    [MemberData(nameof(Parks))]
    public async Task In_awaiting_decision_the_holder_releases_and_a_same_role_non_holder_is_refused(string sample, string type, string state, string role)
    {
        var (engine, store) = World(sample, type, state, 0);
        await Park(engine, "ask", role, "a");

        var other = await Fire(engine, "release", role, "b");
        other.IsOk.ShouldBeFalse();
        other.Violation!.Code.ShouldBe("lease-not-held");
        (await Item(store)).Fields[LeaseFields.ClaimedBy].ShouldBe("a");

        var released = await Fire(engine, "release", role, "a");
        released.IsOk.ShouldBeTrue($"{released.Violation?.Code}: {released.Violation?.Message}");
        var after = await Item(store);
        after.State.ShouldBe("awaiting-decision");
        after.Fields.GetValueOrDefault(LeaseFields.ClaimedBy).ShouldBeNull();
    }
}
