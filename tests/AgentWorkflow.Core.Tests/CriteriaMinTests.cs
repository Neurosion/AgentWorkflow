using Shouldly;
namespace AgentWorkflow.Core.Tests;

// The engine holds criteria as a typed part (list of AC<n> id + text), not as lines parsed out of a section.
// Pins what happens with zero criteria, and a criteria minimum: `holds: [{schema: {required: [criteria], properties: {criteria: {minItems: N}}}}]` under a type makes a review that covers that type's criteria fail until the item has N (`missing-criteria` when absent, `too-few-criteria` below N).
public sealed class CriteriaMinTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static ProductYamlLoader Loader() =>
        new(new ICommandSource[] { new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FakeClock()), new EffectCommands(new FakeClock()),
             new LeaseCommands(new FakeClock()), new HierarchyCommands(), new ActivityCriteriaCommands(new FakeClock()), new ScopeCommands(), new GateCommands() });

    private static CombinedDefinition Combined(string yaml)
    {
        var r = Loader().LoadCombined(yaml);
        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        return r.Value!;
    }

    private static Violation Refused(string yaml)
    {
        var r = Loader().LoadCombined(yaml);
        r.IsOk.ShouldBeFalse();
        return r.Violation!;
    }

    private static Dictionary<string, object?> M(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static List<object?> L(params object?[] v) => [.. v];

    private static Event Submit(string id, string trigger, Dictionary<string, object?> output) =>
        new("submit", id, "reviewer", new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = "rev", ["output"] = output });

    private static ItemSnapshot Item(string id, string state, string type, string? parent = null, int criteria = 0)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        if (parent is not null) fields[HierarchyFields.Parent] = parent;
        if (criteria > 0)
            fields[CriteriaField.Key] = CriteriaField.Numbered(criteria);
        return new ItemSnapshot(id, state, fields, 0);
    }

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(CombinedDefinition def, params ItemSnapshot[] items)
    {
        var store = new InMemoryStateStore();
        foreach (var i in items) store.Seed(i);
        return (EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FakeClock())), store);
    }

    private static string Yaml(string root = "", string storyExtra = "", string criteriaOf = "item") => $$"""
        roles: [reviewer]
        {{root}}
        parts:
          criteria:
            type: array
            items: {type: object, required: [id, text], properties: {id: {type: string}, text: {type: string} } }
            aw-key: id
        types:
          epic:
            initial: open
            {{storyExtra}}
            states:
              open: {}
          story:
            initial: in-review
            states:
              in-review:
                output: {review: {covers: criteria, of: {{criteriaOf}}, findings: activity-records} }
                actions:
                  approved: {roles: reviewer, to: done}
              done: {}
        """;

    // ---- pins: what the engine does without a declaration ----

    [Fact]
    public async Task A_story_with_zero_criteria_passes_a_clean_review_vacuously()
    {
        var (engine, _) = World(Combined(Yaml()), Item("s", "in-review", "story"));

        var r = await engine.Fire(Submit("s", "approved", M(("outcome", "clean"))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
    }

    [Fact]
    public void The_root_criteria_key_is_removed_with_a_pointer_to_parts()
    {
        var refused = Refused(Yaml(root: "criteria: {section: Acceptance Criteria}"));

        refused.Code.ShouldBe("unsupported");
        refused.Message.ShouldContain("parts:");
    }

    // ---- holds: criteria minItems ----

    [Fact]
    public async Task Review_of_an_item_below_its_types_min_is_refused_until_it_has_criteria()
    {
        var def = Combined(Yaml().Replace("  story:\n", "  story:\n    holds: [{schema: {required: [criteria], properties: {criteria: {minItems: 2} } } }]\n"));
        var (engine, store) = World(def, Item("s", "in-review", "story", criteria: 1));

        var refused = await engine.Fire(Submit("s", "approved", M(("outcome", "clean"), ("met", L("AC1")))), Ct);

        refused.Violation!.Code.ShouldBe("too-few-criteria");
        refused.Violation.Message.ShouldContain("2");
        (await store.Get("s", Ct))!.State.ShouldBe("in-review");

        var (engine2, _) = World(def, Item("s", "in-review", "story", criteria: 2));
        var ok = await engine2.Fire(Submit("s", "approved", M(("outcome", "clean"), ("met", L("AC1", "AC2")))), Ct);
        ok.IsOk.ShouldBeTrue(ok.Violation?.Message);
    }

    [Fact]
    public async Task Zero_criteria_is_refused_when_the_type_declares_min_1()
    {
        var def = Combined(Yaml().Replace("  story:\n", "  story:\n    holds: [{schema: {required: [criteria], properties: {criteria: {minItems: 1} } } }]\n"));
        var (engine, _) = World(def, Item("s", "in-review", "story"));

        (await engine.Fire(Submit("s", "approved", M(("outcome", "clean"))), Ct)).Violation!.Code.ShouldBe("missing-criteria");
    }

    [Fact]
    public async Task Criteria_of_parent_uses_the_parents_type_min()
    {
        var def = Combined(Yaml(storyExtra: "holds: [{schema: {required: [criteria], properties: {criteria: {minItems: 1} } } }]", criteriaOf: "parent"));
        var empty = World(def, Item("p", "open", "epic"), Item("s", "in-review", "story", parent: "p"));
        var filled = World(def, Item("p", "open", "epic", criteria: 1), Item("s", "in-review", "story", parent: "p"));

        (await empty.Engine.Fire(Submit("s", "approved", M(("outcome", "clean"))), Ct)).Violation!.Code.ShouldBe("missing-criteria");
        (await filled.Engine.Fire(Submit("s", "approved", M(("outcome", "clean"), ("met", L("AC1")))), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task A_type_without_the_declaration_is_unchanged()
    {
        var def = Combined(Yaml(storyExtra: "holds: [{schema: {required: [criteria], properties: {criteria: {minItems: 1} } } }]"));
        var (engine, _) = World(def, Item("s", "in-review", "story"));

        (await engine.Fire(Submit("s", "approved", M(("outcome", "clean"))), Ct)).IsOk.ShouldBeTrue();
    }

    [Theory]
    [InlineData("holds: [{schema: {properties: {criteria: {minItems: many} } } }]", "invalid-value")]
    [InlineData("holds: [{schema: {properties: {nothing: {minItems: 1} } } }]", "undeclared-part")]
    [InlineData("facets: {criteria: {min: 1}}", "unsupported")]
    [InlineData("criteria: {min: 1}", "unknown-key")]
    public void A_bad_declaration_is_refused_at_load(string declaration, string code) =>
        Refused(Yaml().Replace("  story:\n", $"  story:\n    {declaration}\n")).Code.ShouldBe(code);
}
