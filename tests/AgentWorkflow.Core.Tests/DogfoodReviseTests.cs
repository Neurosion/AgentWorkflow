using Shouldly;
namespace AgentWorkflow.Core.Tests;

// samples/agentworkflow.workflow.yaml: in-place edits of a story. A role edits only the parts it owns, only in the stages where it owns them;
// the state never moves; a foreign live lease refuses the edit.
public sealed class DogfoodReviseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(string state)
    {
        var def = ProductSamplesTests.Load("agentworkflow.workflow.yaml").Value!;
        var store = new InMemoryStateStore();
        var fields = D((HierarchyFields.Type, "story"), ("title", "T"), ("description", "old"), ("use-cases", "old"),
            ("technical-direction", "old"), ("test-plan", "old"),
            ("criteria", new List<object?> { D(("id", "AC1"), ("text", "first")), D(("id", "AC2"), ("text", "second")) }));
        store.Seed(new ItemSnapshot("S-1", state, fields, 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FixedClock()));
        return (engine, store);
    }

    private static Task<Outcome<FireResult>> Fire(PlanningEngine engine, string trigger, string role, object? output = null, string actor = "a") =>
        engine.Fire(new Event("submit", "S-1", role, D(("trigger", trigger), ("actor", actor), ("output", output))), Ct);

    private static Dictionary<string, object?> Text(string part) => D((part, "new"));

    // Role, state, move and output that must be accepted.
    public static TheoryData<string, string, string, string> Allowed => new()
    {
        { "backlog", "business-analyst", "definition-revised", "description" },
        { "backlog", "architect", "definition-revised", "use-cases" },
        { "backlog", "human", "definition-revised", "description" },
        { "defined", "architect", "definition-revised", "description" },
        { "defined", "human", "definition-revised", "use-cases" },
        { "defined", "architect", "direction-revised", "technical-direction" },
        { "architected", "qa", "test-plan-revised", "test-plan" },
    };

    [Theory]
    [MemberData(nameof(Allowed))]
    public async Task A_role_edits_the_parts_it_owns_where_it_owns_them_and_the_state_stays(string state, string role, string move, string part)
    {
        var (engine, store) = World(state);

        var revised = await Fire(engine, move, role, Text(part));

        revised.IsOk.ShouldBeTrue($"{revised.Violation?.Code}: {revised.Violation?.Message}");
        var after = (await store.Get("S-1", Ct))!;
        after.State.ShouldBe(state);
        after.Fields[part].ShouldBe("new");
    }

    // Role, state and move that must be refused, nothing written.
    public static TheoryData<string, string, string, string> Refused => new()
    {
        { "backlog", "dev", "definition-revised", "description" },
        { "architected", "architect", "direction-revised", "technical-direction" },
        { "test-planned", "qa", "test-plan-revised", "test-plan" },
        { "test-planned", "human", "direction-revised", "technical-direction" },
        { "backlog", "architect", "direction-reopened", "technical-direction" },
        { "defined", "architect", "direction-reopened", "technical-direction" },
        { "architected", "qa", "direction-reopened", "technical-direction" },
        { "architected", "dev", "definition-reopened", "description" },
        { "test-planned", "dev", "test-plan-reopened", "test-plan" },
        { "in-progress", "human", "direction-reopened", "technical-direction" },
        { "design-review", "architect", "definition-reopened", "description" },
        { "backlog", "qa", "test-plan-revised", "test-plan" },
        { "backlog", "architect", "direction-revised", "technical-direction" },
        { "defined", "business-analyst", "definition-revised", "description" },
        { "defined", "qa", "test-plan-revised", "test-plan" },
        { "architected", "architect", "definition-revised", "description" },
        { "architected", "business-analyst", "definition-revised", "description" },
        { "test-planned", "architect", "definition-revised", "description" },
        { "test-planned", "dev", "test-plan-revised", "test-plan" },
        { "definition-review", "architect", "definition-revised", "description" },
        { "design-review", "architect", "direction-revised", "technical-direction" },
        { "plan-review", "qa", "test-plan-revised", "test-plan" },
        { "in-progress", "architect", "direction-revised", "technical-direction" },
        { "in-review", "human", "definition-revised", "description" },
        { "merging", "human", "direction-revised", "technical-direction" },
        { "done", "human", "definition-revised", "description" },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Other_roles_and_stages_are_refused_and_nothing_is_written(string state, string role, string move, string part)
    {
        var (engine, store) = World(state);

        var revised = await Fire(engine, move, role, Text(part));

        revised.IsOk.ShouldBeFalse();
        var after = (await store.Get("S-1", Ct))!;
        after.State.ShouldBe(state);
        after.Fields[part].ShouldBe("old");
    }

    // State, role, move, part and the state the story must land in: approved text is changed by reopening the producing stage.
    public static TheoryData<string, string, string, string, string> Reopened => new()
    {
        { "architected", "architect", "direction-reopened", "technical-direction", "defined" },
        { "architected", "human", "definition-reopened", "description", "defined" },
        { "test-planned", "architect", "direction-reopened", "technical-direction", "defined" },
        { "test-planned", "architect", "definition-reopened", "use-cases", "defined" },
        { "test-planned", "qa", "test-plan-reopened", "test-plan", "architected" },
        { "test-planned", "human", "test-plan-reopened", "test-plan", "architected" },
    };

    [Theory]
    [MemberData(nameof(Reopened))]
    public async Task Editing_approved_text_returns_the_story_to_the_stage_that_produces_it(string state, string role, string move, string part, string landsIn)
    {
        var (engine, store) = World(state);

        var reopened = await Fire(engine, move, role, Text(part));

        reopened.IsOk.ShouldBeTrue($"{reopened.Violation?.Code}: {reopened.Violation?.Message}");
        var after = (await store.Get("S-1", Ct))!;
        after.State.ShouldBe(landsIn);
        after.Fields[part].ShouldBe("new");
    }

    [Fact]
    public async Task Reopening_criteria_appends_them_and_returns_the_story()
    {
        var (engine, store) = World("architected");

        var reopened = await Fire(engine, "criteria-reopened", "architect", D(("criteria", new List<object?> { "late" })));

        reopened.IsOk.ShouldBeTrue($"{reopened.Violation?.Code}: {reopened.Violation?.Message}");
        var after = (await store.Get("S-1", Ct))!;
        after.State.ShouldBe("defined");
        ((IEnumerable<object?>)after.Fields["criteria"]!).Cast<IDictionary<string, object?>>().Select(c => (string)c["id"]!).ShouldBe(["AC1", "AC2", "AC3"]);
    }

    [Fact]
    public async Task A_foreign_live_lease_refuses_a_reopen()
    {
        var (engine, store) = World("architected");
        (await Fire(engine, "claim", "qa", actor: "qa-1")).IsOk.ShouldBeTrue();

        var reopened = await Fire(engine, "direction-reopened", "architect", Text("technical-direction"), "arch-1");

        reopened.IsOk.ShouldBeFalse();
        (await store.Get("S-1", Ct))!.State.ShouldBe("architected");
    }

    [Fact]
    public async Task A_foreign_live_lease_refuses_the_edit_and_the_holder_may_edit_and_keeps_it()
    {
        var (engine, store) = World("backlog");
        (await Fire(engine, "claim", "business-analyst", actor: "ba-1")).IsOk.ShouldBeTrue();

        var foreign = await Fire(engine, "definition-revised", "architect", Text("description"), "arch-1");
        var holder = await Fire(engine, "definition-revised", "business-analyst", Text("description"), "ba-1");

        foreign.IsOk.ShouldBeFalse();
        holder.IsOk.ShouldBeTrue($"{holder.Violation?.Code}: {holder.Violation?.Message}");
        (await store.Get("S-1", Ct))!.Fields["description"].ShouldBe("new");
        // The holder can still submit its stage move: the lease survived the edit.
        var drafted = await Fire(engine, "drafted", "business-analyst", D(("description", "d"), ("use-cases", "u"), ("criteria", new List<object?> { "c" })), "ba-1");
        drafted.IsOk.ShouldBeTrue($"{drafted.Violation?.Code}: {drafted.Violation?.Message}");
    }

    [Fact]
    public async Task Existing_criteria_are_reworded_by_id_and_an_unknown_id_is_refused()
    {
        var (engine, store) = World("defined");

        var ok = await Fire(engine, "definition-revised", "architect", D(("criteria", new List<object?> { D(("id", "AC2"), ("text", "reworded")) })));
        var unknown = await Fire(engine, "definition-revised", "architect", D(("criteria", new List<object?> { D(("id", "AC9"), ("text", "x")) })));

        ok.IsOk.ShouldBeTrue($"{ok.Violation?.Code}: {ok.Violation?.Message}");
        unknown.IsOk.ShouldBeFalse();
        var criteria = ((IEnumerable<object?>)(await store.Get("S-1", Ct))!.Fields["criteria"]!).Cast<IDictionary<string, object?>>().ToList();
        criteria.Select(c => (string)c["id"]!).ShouldBe(["AC1", "AC2"]);
        criteria.Single(c => (string)c["id"]! == "AC1")["text"].ShouldBe("first");
        criteria.Single(c => (string)c["id"]! == "AC2")["text"].ShouldBe("reworded");
    }

    [Fact]
    public async Task New_criteria_take_the_next_ids()
    {
        var (engine, store) = World("backlog");

        var added = await Fire(engine, "criteria-added", "business-analyst", D(("criteria", new List<object?> { "third", "fourth" })));

        added.IsOk.ShouldBeTrue($"{added.Violation?.Code}: {added.Violation?.Message}");
        var criteria = ((IEnumerable<object?>)(await store.Get("S-1", Ct))!.Fields["criteria"]!).Cast<IDictionary<string, object?>>().ToList();
        criteria.Select(c => (string)c["id"]!).ShouldBe(["AC1", "AC2", "AC3", "AC4"]);
    }

    [Theory]
    [InlineData("definition-revised")]
    [InlineData("criteria-added")]
    public async Task An_empty_edit_is_refused(string move)
    {
        var (engine, _) = World("backlog");

        var revised = await Fire(engine, move, "business-analyst", D());

        revised.IsOk.ShouldBeFalse();
    }

    [Fact]
    public async Task Other_parts_are_untouched_by_an_edit()
    {
        var (engine, store) = World("defined");

        (await Fire(engine, "direction-revised", "architect", Text("technical-direction"))).IsOk.ShouldBeTrue();

        var fields = (await store.Get("S-1", Ct))!.Fields;
        fields["description"].ShouldBe("old");
        fields["test-plan"].ShouldBe("old");
        fields["title"].ShouldBe("T");
    }
}
