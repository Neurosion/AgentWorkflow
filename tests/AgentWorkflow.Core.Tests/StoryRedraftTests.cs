using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Both sample workflows: the business analyst's `drafted` at backlog redrafts criteria by id. A keyed entry keeps its id, an unkeyed one
// is minted above every id ever held, an unknown or repeated id is refused with nothing written, and the schema refuses AC<n>: labels in text.
public sealed class StoryRedraftTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static List<object?> L(params object?[] items) => [.. items];

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    public static TheoryData<string> Samples => new() { "agentworkflow.workflow.yaml", "agentworkflow.dogfood.workflow.yaml" };

    private static Dictionary<string, object?> Entry(string id, string text) => D(("id", id), ("text", text));

    private static async Task<(PlanningEngine Engine, InMemoryStateStore Store)> World(string sample, bool withCriteria = true)
    {
        var def = ProductSamplesTests.Load(sample).Value!;
        var store = new InMemoryStateStore();
        var fields = D((HierarchyFields.Type, "story"), ("title", "T"), ("description", "d"), ("use-cases", "u"));
        if (withCriteria)
        {
            fields["criteria"] = L(Entry("AC1", "a"), Entry("AC2", "b"), Entry("AC3", "c"));
            fields["minted"] = new Dictionary<string, object?> { ["criteria"] = 3L };
        }
        store.Seed(new ItemSnapshot("S-1", "backlog", fields, 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FixedClock()));
        (await Fire(engine, "claim", null)).IsOk.ShouldBeTrue();
        return (engine, store);
    }

    private static Task<Outcome<FireResult>> Fire(PlanningEngine engine, string trigger, object? output) =>
        engine.Fire(new Event("submit", "S-1", "business-analyst", D(("trigger", trigger), ("actor", "ba-1"), ("output", output))), Ct);

    private static Task<Outcome<FireResult>> Draft(PlanningEngine engine, params object?[] criteria) =>
        Fire(engine, "drafted", D(("description", "d"), ("use-cases", "u"), ("criteria", L(criteria))));

    private static async Task<List<(string Id, string Text)>> Criteria(InMemoryStateStore store) =>
        [.. ((IEnumerable<object?>)(await store.Get("S-1", Ct))!.Fields["criteria"]!).Cast<IDictionary<string, object?>>().Select(c => ((string)c["id"]!, (string)c["text"]!))];

    private static async Task<long> Minted(InMemoryStateStore store) =>
        (long)((IReadOnlyDictionary<string, object?>)(await store.Get("S-1", Ct))!.Fields["minted"]!)["criteria"]!;

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task A_redraft_keeps_ids_and_replaces_the_text(string sample)
    {
        var (engine, store) = await World(sample);

        var r = await Draft(engine, Entry("AC1", "a"), Entry("AC2", "b2"));

        r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");
        (await Criteria(store)).ShouldBe([("AC1", "a"), ("AC2", "b2")]);
        (await store.Get("S-1", Ct))!.State.ShouldBe("definition-review");
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task A_dropped_id_is_never_handed_out_again(string sample)
    {
        var (engine, store) = await World(sample);
        (await Draft(engine, Entry("AC1", "a"), Entry("AC2", "b"), "d")).IsOk.ShouldBeTrue();
        (await Criteria(store)).ShouldBe([("AC1", "a"), ("AC2", "b"), ("AC4", "d")]);
        (await Minted(store)).ShouldBe(4L);
        store.Seed((await store.Get("S-1", Ct))! with { State = "backlog" });
        (await Fire(engine, "claim", null)).IsOk.ShouldBeTrue();

        var r = await Draft(engine, Entry("AC1", "a"), Entry("AC2", "b"), "e");

        r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");
        (await Criteria(store)).ShouldBe([("AC1", "a"), ("AC2", "b"), ("AC5", "e")]);
        (await Minted(store)).ShouldBe(5L);
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task An_unknown_id_is_refused_naming_it_and_nothing_is_written(string sample)
    {
        var (engine, store) = await World(sample);

        var r = await Draft(engine, Entry("AC1", "a"), Entry("AC9", "x"));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("AC9");
        (await Criteria(store)).ShouldBe([("AC1", "a"), ("AC2", "b"), ("AC3", "c")]);
        (await store.Get("S-1", Ct))!.State.ShouldBe("backlog");
        (await Minted(store)).ShouldBe(3L);
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task A_removed_id_at_or_below_the_high_water_is_restored_as_given(string sample)
    {
        var (engine, store) = await World(sample);
        (await Draft(engine, Entry("AC1", "a"), "d")).IsOk.ShouldBeTrue();
        (await Criteria(store)).ShouldBe([("AC1", "a"), ("AC4", "d")]);
        store.Seed((await store.Get("S-1", Ct))! with { State = "backlog" });
        (await Fire(engine, "claim", null)).IsOk.ShouldBeTrue();

        var r = await Draft(engine, Entry("AC1", "a"), Entry("AC3", "c2"), Entry("AC4", "d"));

        r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");
        (await Criteria(store)).ShouldBe([("AC1", "a"), ("AC3", "c2"), ("AC4", "d")]);
        (await Minted(store)).ShouldBe(4L);
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task An_entry_with_text_and_no_id_is_a_new_criterion(string sample)
    {
        var (engine, store) = await World(sample);

        var r = await Draft(engine, Entry("AC1", "a"), D(("text", "n")));

        r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");
        (await Criteria(store)).ShouldBe([("AC1", "a"), ("AC4", "n")]);
    }

    [Theory]
    [InlineData("id-only")]
    [InlineData("extra-key")]
    public async Task An_entry_without_text_or_with_an_extra_key_is_refused(string shape)
    {
        var (engine, store) = await World("agentworkflow.workflow.yaml");
        var bad = shape == "id-only" ? D(("id", "AC1")) : D(("text", "n"), ("extra", "x"));

        var r = await Draft(engine, bad);

        r.IsOk.ShouldBeFalse();
        (await Criteria(store)).ShouldBe([("AC1", "a"), ("AC2", "b"), ("AC3", "c")]);
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task An_id_above_the_high_water_is_refused_at_the_boundary(string sample)
    {
        var (engine, store) = await World(sample);

        var atWater = await Draft(engine, Entry("AC3", "c"));
        store.Seed((await store.Get("S-1", Ct))! with { State = "backlog" });
        (await Fire(engine, "claim", null)).IsOk.ShouldBeTrue();
        var above = await Draft(engine, Entry("AC4", "x"));

        atWater.IsOk.ShouldBeTrue($"{atWater.Violation?.Code}: {atWater.Violation?.Message}");
        above.IsOk.ShouldBeFalse();
        above.Violation!.Code.ShouldBe("unknown-id");
        above.Violation.Message.ShouldContain("AC4");
        (await Criteria(store)).ShouldBe([("AC3", "c")]);
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task An_id_used_twice_is_refused_naming_it(string sample)
    {
        var (engine, store) = await World(sample);

        var r = await Draft(engine, Entry("AC2", "b"), Entry("AC2", "b2"));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("invalid-edit");
        r.Violation.Message.ShouldContain("AC2");
        (await Criteria(store)).ShouldBe([("AC1", "a"), ("AC2", "b"), ("AC3", "c")]);
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task Criteria_resent_without_ids_are_a_full_replace_with_fresh_ids(string sample)
    {
        var (engine, store) = await World(sample);

        var r = await Draft(engine, "x", "y");

        r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");
        (await Criteria(store)).ShouldBe([("AC4", "x"), ("AC5", "y")]);
        (await Minted(store)).ShouldBe(5L);
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task A_story_with_no_criteria_gets_AC1_and_up(string sample)
    {
        var (engine, store) = await World(sample, withCriteria: false);

        var r = await Draft(engine, "p", "q");

        r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");
        (await Criteria(store)).ShouldBe([("AC1", "p"), ("AC2", "q")]);
        (await Minted(store)).ShouldBe(2L);
    }

    public static TheoryData<string, string> Labelled()
    {
        var data = new TheoryData<string, string>();
        foreach (var sample in new[] { "agentworkflow.workflow.yaml", "agentworkflow.dogfood.workflow.yaml" })
            foreach (var text in new[] { "AC5: foo", "  AC12: foo", "AC1: a" })
                data.Add(sample, text);
        return data;
    }

    [Theory]
    [MemberData(nameof(Labelled))]
    public async Task Text_carrying_an_AC_label_is_refused_and_nothing_is_written(string sample, string text)
    {
        var (engine, store) = await World(sample);

        var plain = await Draft(engine, text);
        var keyed = await Draft(engine, Entry("AC1", text));

        plain.IsOk.ShouldBeFalse();
        keyed.IsOk.ShouldBeFalse();
        (await Criteria(store)).ShouldBe([("AC1", "a"), ("AC2", "b"), ("AC3", "c")]);
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task Text_that_mentions_an_AC_without_a_label_is_accepted(string sample)
    {
        var (engine, store) = await World(sample);

        var r = await Draft(engine, "see AC5 note");

        r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");
        (await Criteria(store)).Single().Text.ShouldBe("see AC5 note");
    }

    [Theory]
    [InlineData("AC")]
    [InlineData("ac1")]
    [InlineData("X1")]
    [InlineData("AC0x")]
    public async Task A_malformed_id_is_refused(string id)
    {
        var (engine, store) = await World("agentworkflow.workflow.yaml");

        var r = await Draft(engine, Entry(id, "x"));

        r.IsOk.ShouldBeFalse();
        (await Criteria(store)).ShouldBe([("AC1", "a"), ("AC2", "b"), ("AC3", "c")]);
    }

    [Fact]
    public async Task An_empty_criteria_list_is_refused()
    {
        var (engine, store) = await World("agentworkflow.workflow.yaml");

        var r = await Draft(engine);

        r.IsOk.ShouldBeFalse();
        (await Criteria(store)).Count.ShouldBe(3);
    }

    [Fact]
    public async Task Legacy_labelled_text_does_not_block_a_move_that_leaves_criteria_alone()
    {
        var (engine, store) = await World("agentworkflow.workflow.yaml");
        var item = (await store.Get("S-1", Ct))!;
        var fields = item.Fields.ToDictionary(p => p.Key, p => p.Value);
        fields["criteria"] = L(Entry("AC1", "AC1: a"));
        store.Seed(item with { Fields = fields });

        var r = await Fire(engine, "definition-revised", D(("description", "new")));

        r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");
    }
}
