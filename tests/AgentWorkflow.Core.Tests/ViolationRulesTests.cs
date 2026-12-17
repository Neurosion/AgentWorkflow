using Shouldly;
namespace AgentWorkflow.Core.Tests;

// A refusal names the guard or link that refused (Violation.Rules): identifiers only, never values.
public sealed class ViolationRulesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private const string Yaml = """
        roles: [dev]
        links:
          - name: depends-on
            sources: [story]
            targets: [story]
            cardinality: many
            cycles: false
            inverse: required-by
            if:
              - {on: [claim, close, both, twice], command: deps-satisfied, inputs: {link: depends-on}}
              - {on: [gated], command: lease-claimed-by, inputs: {actor: alice}}
        parts:
          links: {type: object, additionalProperties: {type: array, items: {type: string}}}

        types:
          story:
            initial: open
            states:
              open:
                actions:
                  claim: {roles: dev, to: working}
                  gated: {roles: dev, to: working}
                  close: {roles: dev, to: done, if: {children: {type: task, all-in: done, min: 1}}}
                  both: {roles: dev, to: done, if: [{children: {type: task, all-in: done, min: 1}}, {lease-claimed-by: true}]}
                  twice: {roles: dev, to: done, if: [{children: {type: task, all-in: done, min: 1}}, {children: {type: task, all-in: open, min: 1}}]}
              working: {}
              done: {satisfies-dependencies: true}
          task:
            initial: open
            states:
              open: {}
              done: {}
        """;

    private static (PlanningEngine Engine, CombinedDefinition Def) World(params ItemSnapshot[] items)
    {
        var loader = new ProductYamlLoader([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FakeClock()),
            new EffectCommands(new FakeClock()), new LeaseCommands(new FakeClock()), new HierarchyCommands(), new ActivityCriteriaCommands(new FakeClock())]);
        var loaded = loader.LoadCombined(Yaml);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Message);
        var store = new InMemoryStateStore();
        foreach (var i in items) store.Seed(i);
        return (EngineRig.Create(store, loaded.Value!.Registry, loaded.Value.Actions), loaded.Value);
    }

    private static ItemSnapshot Item(string id, string state, string type, string? parent = null, params string[] dependsOn)
    {
        var f = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        if (parent is not null) f[HierarchyFields.Parent] = parent;
        if (dependsOn.Length > 0) f["links"] = new Dictionary<string, object?> { ["depends-on"] = dependsOn.Cast<object?>().ToList() };
        return new ItemSnapshot(id, state, f, 0);
    }

    private static Event Submit(string id, string trigger) =>
        new("submit", id, "dev", new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = "alice" });

    [Fact]
    public async Task A_failing_guard_names_itself()
    {
        var (engine, _) = World(Item("S", "open", "story"));

        var refused = (await engine.Fire(Submit("S", "close"), Ct)).Violation!;

        refused.Code.ShouldBe("children-incomplete");
        refused.Rules.ShouldBe(["children-all-in"]);
    }

    [Fact]
    public async Task Several_failing_guards_list_each_rule_once_in_order()
    {
        var (engine, _) = World(Item("S", "open", "story"));

        (await engine.Fire(Submit("S", "both"), Ct)).Violation!.Rules.ShouldBe(["children-all-in", "lease-claimed-by"]);
        (await engine.Fire(Submit("S", "twice"), Ct)).Violation!.Rules.ShouldBe(["children-all-in"]);
        var explained = (await engine.Explain("S", "dev", new Dictionary<string, object?> { ["actor"] = "alice" }, Ct)).Value!
            .Single(m => m.Move.Action == "story:open/both").Blockers;
        explained.Select(b => b.Rules!.Single()).ShouldBe(["children-all-in", "lease-claimed-by"]);
    }

    [Fact]
    public async Task A_failing_link_names_its_kind_and_keeps_its_message()
    {
        var (engine, _) = World(Item("A", "open", "story", null, "B"), Item("B", "open", "story"));

        var refused = (await engine.Fire(Submit("A", "claim"), Ct)).Violation!;

        refused.Code.ShouldBe("link-unsatisfied");
        refused.Rules.ShouldBe(["depends-on"]);
        refused.Message.ShouldBe("\"claim\" refused: link \"depends-on\" to B is not satisfied (B is in open).");
    }

    [Fact]
    public async Task A_link_guard_that_answers_false_names_its_kind()
    {
        var (engine, _) = World(Item("A", "open", "story"));

        var refused = (await engine.Fire(Submit("A", "gated"), Ct)).Violation!;

        refused.Code.ShouldBe("link-unsatisfied");
        refused.Rules.ShouldBe(["depends-on"]);
        refused.Message.ShouldBe("\"gated\" refused: link \"depends-on\" is not satisfied.");
    }

    [Fact]
    public async Task A_violation_raised_with_no_rule_has_none()
    {
        var (engine, _) = World(Item("S", "open", "story"));

        (await engine.Fire(Submit("S", "nope"), Ct)).Violation!.Rules.ShouldBeNull();
        new Violation("schema-invalid", "x", "$.a").Rules.ShouldBeNull();
    }
}
