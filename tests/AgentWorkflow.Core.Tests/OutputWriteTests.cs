using Shouldly;
namespace AgentWorkflow.Core.Tests;

public sealed class OutputWriteTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static Dictionary<string, object?> M(params (string, object?)[] e) => e.ToDictionary(x => x.Item1, x => x.Item2);

    private const string Yaml = """
        roles: [dev]
        label: title
        parts:
          tag: {type: string}
          title: {type: string, pattern: "^[^\\n]*\\S[^\\n]*$", title: Title}
          links: {type: object, additionalProperties: {type: array, items: {type: string}}}
          depends-on: {type: array, items: {type: string}, aw-link: depends-on}
          criteria:
            type: array
            items:
              type: object
              required: [id, text]
              properties: {id: {type: string}, text: {type: string, pattern: "\\S"}}
            aw-key: id
            aw-mint: {key: id, prefix: AC, shorthand: text}

        types:
          story:
            initial: open
            states:
              open:
                actions:
                  plan:
                    roles: dev
                    to: planned
                    output: {schema: plan.json, activities: [note], children: {items: {types: [task]}}}
              planned:
                actions:
                  prune:
                    roles: dev
                    to: planned
                    output: {ids: stale}
                    effects: [{target: children, named: stale, set: {tag: gone}}]
          task:
            initial: todo
            states:
              todo: {}
        """;

    private static readonly string Schemas = TestSchemas.Folder(("plan.json", TestSchemas.Object(["title"], "title", "activities", "depends-on", "items")));

    private static async Task<(PlanningEngine Engine, InMemoryStateStore Store)> World(string state = "open")
    {
        var def = new ProductYamlLoader([new OutputCommands(), new OutputWriteCommands(new FixedClock()), new EffectCommands(new FixedClock()), new LeaseCommands(new FixedClock())],
            schemaRoot: Schemas).LoadCombined(Yaml);
        def.IsOk.ShouldBeTrue(def.Violation?.Code + def.Violation?.Message);
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("s", state, M((HierarchyFields.Type, "story")), 0));
        store.Seed(new ItemSnapshot("x", "todo", M((HierarchyFields.Type, "task")), 0));
        var engine = EngineRig.Create(store, def.Value!.Registry, def.Value.Actions, def.Value.ToEngineOptions(new FixedClock()));
        await Task.CompletedTask;
        return (engine, store);
    }

    private static Event Submit(string trigger, Dictionary<string, object?> output) =>
        new("submit", "s", "dev", M(("trigger", trigger), ("actor", "dev"), ("output", output)));

    private static List<object?> L(params object?[] v) => [.. v];

    [Fact]
    public async Task Bound_parts_activities_and_children_are_written()
    {
        var (engine, store) = await World();

        var r = await engine.Fire(Submit("plan", M(
            ("title", "Plan it"),
            ("activities", L(M(("kind", "note"), ("outcome", "ok"), ("note", "n")))),
            ("depends-on", L("x")),
            ("items", L(M(("key", "a"), ("type", "task"), ("title", "A")), M(("type", "task"), ("title", "B")), M(("type", "task"), ("title", "C")))))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        var s = (await store.Get("s", Ct))!;
        s.State.ShouldBe("planned");
        s.Fields["title"].ShouldBe("Plan it");
        s.Read<Activities>().Value!.Items.Single().Kind.ShouldBe("note");
        s.Read<Relations>().Value!.Targets("depends-on").ShouldBe(["x"]);
        var a = (await store.Get("s.a", Ct))!;
        a.State.ShouldBe("todo");
        a.Fields[HierarchyFields.Type].ShouldBe("task");
        a.Fields[HierarchyFields.Parent].ShouldBe("s");
        (await store.Get("s.1", Ct))!.Fields["title"].ShouldBe("B");
        (await store.Get("s.2", Ct))!.Fields["title"].ShouldBe("C");
    }

    [Fact]
    public async Task Child_criteria_go_through_the_criteria_writer()
    {
        var (engine, store) = await World();

        var r = await engine.Fire(Submit("plan", M(("title", "T"),
            ("items", L(M(("key", "a"), ("type", "task"), ("title", "A"), ("criteria", L("first", M(("text", "second")))))
            )))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        CriteriaField.Read((await store.Get("s.a", Ct))!).ShouldBe([("AC1", "first"), ("AC2", "second")]);
    }

    [Fact]
    public async Task Bad_child_criteria_refuse_the_submit()
    {
        var (engine, store) = await World();

        var r = await engine.Fire(Submit("plan", M(("title", "T"),
            ("items", L(M(("key", "a"), ("type", "task"), ("title", "A"), ("criteria", L(" ")))))
            )), Ct);

        r.IsOk.ShouldBeFalse();
        (await store.Get("s.a", Ct)).ShouldBeNull();
    }

    [Theory]
    [InlineData("kind")]
    [InlineData("type")]
    [InlineData("unknown-property")]
    [InlineData("link-target")]
    [InlineData("duplicate-key")]
    [InlineData("revise")]
    public async Task Bad_output_is_refused_and_nothing_is_written(string defect)
    {
        var (engine, store) = await World();
        var output = M(("title", "T"));
        switch (defect)
        {
            case "kind": output["activities"] = L(M(("kind", "other"), ("outcome", "ok"))); break;
            case "type": output["items"] = L(M(("type", "epic"), ("title", "A"))); break;
            case "unknown-property": output["blocks"] = L("x"); break;
            case "link-target": output["depends-on"] = L("nope"); break;
            case "duplicate-key": output["items"] = L(M(("key", "a"), ("type", "task"), ("title", "A")), M(("key", "a"), ("type", "task"), ("title", "B"))); break;
            case "revise": output["items"] = L(M(("id", "s.1"), ("type", "task"), ("title", "A"))); break;
        }

        (await engine.Fire(Submit("plan", output), Ct)).IsOk.ShouldBeFalse();

        (await store.Get("s", Ct))!.State.ShouldBe("open");
        (await store.Get("s.a", Ct)).ShouldBeNull();
    }

    // The title part's own schema decides what a title may be; here non-blank and one line.
    [Theory]
    [InlineData("")]
    [InlineData("two\nlines")]
    public async Task A_title_its_part_schema_refuses_blocks_the_move(string title)
    {
        var (engine, store) = await World();

        (await engine.Fire(Submit("plan", M(("title", title))), Ct)).IsOk.ShouldBeFalse();

        (await store.Get("s", Ct))!.State.ShouldBe("open");
    }

    [Fact]
    public async Task Ids_must_be_children_and_named_effects_touch_only_them()
    {
        var (engine, store) = await World("planned");
        store.Seed(new ItemSnapshot("c1", "todo", M((HierarchyFields.Type, "task"), (HierarchyFields.Parent, "s")), 0));
        store.Seed(new ItemSnapshot("c2", "todo", M((HierarchyFields.Type, "task"), (HierarchyFields.Parent, "s")), 0));

        (await engine.Fire(Submit("prune", M(("stale", L("x")))), Ct)).IsOk.ShouldBeFalse(); // x is not a child

        var r = await engine.Fire(Submit("prune", M(("stale", L("c1")))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (await store.Get("c1", Ct))!.Fields["tag"].ShouldBe("gone");
        (await store.Get("c2", Ct))!.Fields.ContainsKey("tag").ShouldBeFalse();
    }
}
