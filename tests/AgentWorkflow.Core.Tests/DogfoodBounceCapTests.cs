using Shouldly;
namespace AgentWorkflow.Core.Tests;

// samples/agentworkflow.workflow.yaml: every review state allows two send-backs and `reset-on: [awaiting-decision]` restarts the count after a human answers.
// The seeded rows put the log at the cap or one short of it; the walked rows drive a code or security review through its real moves.
public sealed class DogfoodBounceCapTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    // type, review state, role that claims and reviews, state a bounce returns to.
    public static IEnumerable<TheoryDataRow<string, string, string, string>> Reviews() =>
    [
        new("story", "definition-review", "spec-reviewer", "backlog"),
        new("story", "design-review", "spec-reviewer", "defined"),
        new("story", "plan-review", "spec-reviewer", "architected"),
        new("spike", "in-review", "spec-reviewer", "backlog"),
        new("task", "in-review", "code-reviewer", "backlog"),
        new("code-review", "pending", "code-reviewer", "changes-requested"),
        new("security-review", "pending", "security-reviewer", "changes-requested"),
    ];

    // The log at the cap, or one send-back short of it. A state entered by a submit counts its own entries, the third being the third round.
    // A code or security review starts in `pending` with nothing logged, so it counts the send-backs.
    private static IReadOnlyList<object?> Log(string type, string state, bool atCap, params string[] after)
    {
        var (counted, cap) = type is "code-review" or "security-review" ? ("changes-requested", 2) : (state, 3);
        return Entries(counted, atCap ? cap : cap - 1, after);
    }

    private static IReadOnlyList<object?> Entries(string state, int into, params string[] after) =>
        (IReadOnlyList<object?>)TransitionLog.Encode(new TransitionLog(
            [.. Enumerable.Repeat(new LogEntry("bounce", "x", state, "r", 1), into), .. after.Select(s => new LogEntry("answer", "y", s, "r", 2))]))!;

    private static string SamplesDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "samples", "features"))) return Path.Combine(d.FullName, "samples");
        throw new DirectoryNotFoundException("samples not found above the test binary");
    }

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(string type, string state, IReadOnlyList<object?> log)
    {
        var clock = new FixedClock();
        var loaded = new ProductYamlLoader(
            [SampleRepo.Catalog(), new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
             new LeaseCommands(clock), new ActivityCriteriaCommands(clock), new LinkCommands(), new ScopeCommands(),
             new HierarchyCommands(), new GateCommands()],
            schemaRoot: SamplesDir()).LoadCombined(SampleRepo.WithoutFindingFixGate(File.ReadAllText(Path.Combine(SamplesDir(), "agentworkflow.workflow.yaml"))));
        var def = loaded.Value!;
        var store = new InMemoryStateStore();
        var fields = D((HierarchyFields.Type, type), ("log", log));
        // Reviews of a story claim only while the story is in-review.
        if (type is "code-review" or "security-review")
        {
            store.Seed(new ItemSnapshot("S-1", "in-review", D((HierarchyFields.Type, "story")), 0));
            fields[HierarchyFields.Parent] = "S-1";
        }
        store.Seed(new ItemSnapshot("X-1", state, fields, 0));
        return (EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(clock)), store);
    }

    private static Task<Outcome<FireResult>> Fire(PlanningEngine engine, string trigger, string role, object? output = null) =>
        engine.Fire(new Event("submit", "X-1", role, D(("trigger", trigger), ("actor", "a"), ("output", output))), Ct);

    // Spec and task reviews record findings as text; code and security reviews file finding children. A design review may also name stale children.
    private static Dictionary<string, object?> Findings(string type, string state)
    {
        var finding = type.EndsWith("-review", StringComparison.Ordinal) && state == "pending" ? D(("title", "t")) : D(("title", "t"), ("text", "x"));
        var output = D(("outcome", "findings"), ("met", new List<object?>()), ("unmet", new List<object?>()), ("findings", new List<object?> { finding }));
        if (state == "design-review") output["obsolete"] = new List<object?>();
        return output;
    }

    private static readonly Dictionary<string, object?> Ask = D(("items", new List<object?> { D(("type", "decision"), ("title", "q")) }));

    [Theory]
    [MemberData(nameof(Reviews))]
    public async Task At_the_cap_changes_requested_is_closed_and_escalation_parks_the_item(string type, string state, string role, string back)
    {
        var (engine, store) = World(type, state, Log(type, state, atCap: true));
        (await Fire(engine, "claim", role)).IsOk.ShouldBeTrue();

        var bounce = await Fire(engine, "changes-requested", role, Findings(type, state));
        bounce.IsOk.ShouldBeFalse();
        bounce.Violation!.Code.ShouldBe("iterations-exceeded");

        var escalated = await Fire(engine, "escalated", role, Ask);
        escalated.IsOk.ShouldBeTrue($"{escalated.Violation?.Code}: {escalated.Violation?.Message}");
        var parked = (await store.Get("X-1", Ct))!;
        parked.State.ShouldBe("awaiting-decision");
        parked.Fields["return-to"].ShouldBe(back);
    }

    [Theory]
    [MemberData(nameof(Reviews))]
    public async Task Below_the_cap_escalation_is_closed_and_changes_requested_returns_the_work(string type, string state, string role, string back)
    {
        var (engine, store) = World(type, state, Log(type, state, atCap: false));
        (await Fire(engine, "claim", role)).IsOk.ShouldBeTrue();

        var early = await Fire(engine, "escalated", role, Ask);
        early.IsOk.ShouldBeFalse();
        early.Violation!.Code.ShouldBe("iterations-exceeded");

        var bounce = await Fire(engine, "changes-requested", role, Findings(type, state));
        bounce.IsOk.ShouldBeTrue($"{bounce.Violation?.Code}: {bounce.Violation?.Message}");
        (await store.Get("X-1", Ct))!.State.ShouldBe(back);
    }

    [Theory]
    [MemberData(nameof(Reviews))]
    public async Task Entries_before_an_awaiting_decision_stop_counting(string type, string state, string role, string back)
    {
        var (engine, store) = World(type, state, Log(type, state, atCap: true, "awaiting-decision"));
        (await Fire(engine, "claim", role)).IsOk.ShouldBeTrue();

        var bounce = await Fire(engine, "changes-requested", role, Findings(type, state));
        bounce.IsOk.ShouldBeTrue($"{bounce.Violation?.Code}: {bounce.Violation?.Message}");
        (await store.Get("X-1", Ct))!.State.ShouldBe(back);
    }

    [Theory]
    [InlineData("code-review", "code-reviewer")]
    [InlineData("security-review", "security-reviewer")]
    public async Task A_review_is_sent_back_twice_and_the_third_round_escalates_until_a_human_answers(string type, string role)
    {
        var (engine, store) = World(type, "pending", Entries("pending", 0));

        await SendBack(engine, store, type, role);
        await SendBack(engine, store, type, role);

        (await Fire(engine, "claim", role)).IsOk.ShouldBeTrue();
        var third = await Fire(engine, "changes-requested", role, Findings(type, "pending"));
        third.IsOk.ShouldBeFalse();
        third.Violation!.Code.ShouldBe("iterations-exceeded");
        (await Fire(engine, "escalated", role, Ask)).IsOk.ShouldBeTrue();

        var decision = (await store.Find(new ItemFilter(Fields: D((HierarchyFields.Type, "decision"))), Ct)).Single();
        await Submit(engine, decision.Id, "answer", "human", D(("answer", "ok")));
        (await store.Get("X-1", Ct))!.State.ShouldBe("pending");
        await SendBack(engine, store, type, role);
        await SendBack(engine, store, type, role);
    }

    // One round: sent back, then every filed finding fixed, which returns the review to pending.
    private static async Task SendBack(PlanningEngine engine, InMemoryStateStore store, string type, string role)
    {
        await Submit(engine, "X-1", "claim", role);
        var sent = await Submit(engine, "X-1", "changes-requested", role, Findings(type, "pending"));
        foreach (var finding in sent.Created!)
        {
            await Submit(engine, finding, "claim", "dev");
            await Submit(engine, finding, "fixed", "dev");
        }

        (await store.Get("X-1", Ct))!.State.ShouldBe("pending");
    }

    private static async Task<FireResult> Submit(PlanningEngine engine, string id, string trigger, string role, object? output = null)
    {
        var result = await engine.Fire(new Event("submit", id, role, D(("trigger", trigger), ("actor", "a"), ("output", output ?? D()))), Ct);
        result.IsOk.ShouldBeTrue($"{trigger}: {result.Violation?.Code}: {result.Violation?.Message}");
        return result.Value!;
    }
}
