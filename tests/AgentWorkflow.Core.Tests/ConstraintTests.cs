using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Part constraints. One checker (Constraints.Check) behind write, review, guard and audit; declared per type under `holds:`.
public sealed class ConstraintTests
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

    private static ItemSnapshot Item(string state, params (string, object?)[] fields) =>
        new("i", state, fields.ToDictionary(f => f.Item1, f => f.Item2), 0);

    private static List<object?> L(params object?[] v) => [.. v];

    private static Dictionary<string, object?> Crit(string id, string text) => new() { ["id"] = id, ["text"] = text };


    // ---- the checker ----

    private static Constraint Holds(string part, Dictionary<string, object?> schema, bool required = false, string? code = null, string? message = null, IReadOnlyList<string>? states = null)
    {
        var whole = new Dictionary<string, object?> { ["properties"] = new Dictionary<string, object?> { [part] = schema } };
        if (required) whole["required"] = L(part);
        var arg = new Dictionary<string, object?> { ["schema"] = whole, ["parts"] = new Dictionary<string, object?> { [part] = new Dictionary<string, object?>() } };
        return Constraints.Make(part, Predicates.Holds, arg, code, message, states);
    }

    private static Dictionary<string, object?> S(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    // The engine's JSON Schema evaluator, as the loader wires it.
    private static SchemaEvaluator Evaluate =>
        Combined(Yaml("[{schema: {properties: {size: {type: string}}}}]")).Constraints!.Evaluate!;

    private static Task<Violation?> Check(Constraint c, ItemSnapshot item, IItemIndex? index = null) => Constraints.Check(c, item, index, Ct, Evaluate);

    [Fact]
    public async Task Min_counts_list_entries_text_length_and_number_value()
    {
        var min2 = Holds("criteria", S(("minItems", 2L)));
        (await Check(min2, Item("s", ("criteria", L(Crit("AC1", "a")))))).ShouldNotBeNull().Code.ShouldBe("too-few-criteria");
        (await Check(min2, Item("s", ("criteria", L(Crit("AC1", "a"), Crit("AC2", "b")))))).ShouldBeNull();
        (await Check(Holds("title", S(("minLength", 3L))), Item("s", ("title", "ab")))).ShouldNotBeNull().Code.ShouldBe("too-few-title");
        (await Check(Holds("priority", S(("minimum", 1L))), Item("s", ("priority", 0L)))).ShouldNotBeNull().Code.ShouldBe("too-few-priority");
        (await Check(Holds("priority", S(("minimum", 1L))), Item("s", ("priority", 2L)))).ShouldBeNull();
    }

    [Fact]
    public async Task Max_refuses_more_than_n_and_allows_absent()
    {
        var max1 = Holds("tags", S(("maxItems", 1L)));
        (await Check(max1, Item("s", ("tags", L("a", "b"))))).ShouldNotBeNull().Code.ShouldBe("too-many-tags");
        (await Check(max1, Item("s"))).ShouldBeNull();
    }

    [Fact]
    public async Task Required_refuses_absent_and_a_pattern_refuses_blank()
    {
        var req = Holds("title", S(("pattern", @"\S")), required: true);
        (await Check(req, Item("s"))).ShouldNotBeNull().Code.ShouldBe("missing-title");
        (await Check(req, Item("s", ("title", " ")))).ShouldNotBeNull().Code.ShouldBe("title-pattern");
        (await Check(req, Item("s", ("title", "x")))).ShouldBeNull();
        (await Check(Holds("tags", S(("minItems", 1L)), required: true), Item("s", ("tags", L())))).ShouldNotBeNull().Code.ShouldBe("too-few-tags");
    }

    [Fact]
    public async Task Pattern_checks_text_and_every_list_element_field()
    {
        var p = Holds("title", S(("pattern", "^[a-z]+$")));
        (await Check(p, Item("s", ("title", "abc")))).ShouldBeNull();
        (await Check(p, Item("s", ("title", "abc1")))).ShouldNotBeNull().Code.ShouldBe("title-pattern");
        var element = Holds("criteria", S(("items", S(("properties", S(("text", S(("pattern", "^[^!]+$")))))))), code: "no-bang");
        (await Check(element, Item("s", ("criteria", L(Crit("AC1", "ok"), Crit("AC2", "bad!")))))).ShouldNotBeNull().Code.ShouldBe("no-bang");
    }

    [Fact]
    public async Task A_pattern_that_runs_too_long_is_a_violation_not_a_hang()
    {
        var evil = Holds("title", S(("pattern", "^(a+)+$")));
        var r = await Check(evil, Item("s", ("title", new string('a', 40) + "!")));
        r.ShouldNotBeNull().Code.ShouldBe("pattern-timeout");
    }

    [Fact]
    public async Task Enum_checks_scalar_and_each_list_element()
    {
        var one = Holds("size", S(("enum", L("s", "m"))));
        (await Check(one, Item("s", ("size", "m")))).ShouldBeNull();
        (await Check(one, Item("s", ("size", "xl")))).ShouldNotBeNull().Code.ShouldBe("size-not-allowed");
        (await Check(Holds("tags", S(("items", S(("enum", L("a", "b")))))), Item("s", ("tags", L("a", "c"))))).ShouldNotBeNull().Code.ShouldBe("tags-not-allowed");
    }

    [Fact]
    public async Task Any_other_failing_keyword_is_invalid_part()
    {
        var t = Holds("size", S(("type", "string")));
        (await Check(t, Item("s", ("size", 3L)))).ShouldNotBeNull().Code.ShouldBe("invalid-part");
    }

    [Fact]
    public async Task Unique_items_refuses_a_repeat_within_the_list()
    {
        var u = Holds("tags", S(("uniqueItems", true)));
        (await Check(u, Item("s", ("tags", L("a", "b"))))).ShouldBeNull();
        (await Check(u, Item("s", ("tags", L("a", "a"))))).ShouldNotBeNull().Code.ShouldBe("tags-not-unique");
    }

    [Fact]
    public async Task Unique_true_refuses_a_repeat_within_the_list()
    {
        var u = Constraints.Make("tags", "unique", true);
        (await Check(u, Item("s", ("tags", L("a", "b"))))).ShouldBeNull();
        (await Check(u, Item("s", ("tags", L("a", "a"))))).ShouldNotBeNull().Code.ShouldBe("tags-not-unique");
    }

    [Fact]
    public async Task Unique_items_refuses_a_value_another_item_of_the_type_holds()
    {
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("other", "open", new Dictionary<string, object?> { ["type"] = "task", ["key"] = "K1" }, 0));
        store.Seed(new ItemSnapshot("different", "open", new Dictionary<string, object?> { ["type"] = "bug", ["key"] = "K2" }, 0));
        var u = Constraints.Make("key", "unique", "items");

        (await Check(u, Item("open", ("type", "task"), ("key", "K1")), store)).ShouldNotBeNull().Message.ShouldContain("other");
        (await Check(u, Item("open", ("type", "task"), ("key", "K2")), store)).ShouldBeNull();
        (await Check(u, Item("open", ("type", "task"), ("key", "K1")))).ShouldNotBeNull().Code.ShouldBe("no-item-index");
    }

    [Fact]
    public async Task A_constraint_limited_to_states_ignores_items_elsewhere()
    {
        var c = Holds("title", S(), required: true, states: ["ready"]);
        (await Check(c, Item("backlog"))).ShouldBeNull();
        (await Check(c, Item("ready"))).ShouldNotBeNull();
    }

    [Fact]
    public async Task Code_and_message_override_the_defaults()
    {
        var c = Holds("title", S(), required: true, code: "need-title", message: "Give it a title.");
        var v = await Check(c, Item("s"));
        v.ShouldNotBeNull().Code.ShouldBe("need-title");
        v.Message.ShouldBe("Give it a title.");
    }

    [Fact]
    public void Constraints_round_trip_through_their_tree_form()
    {
        var c = Holds("size", S(("enum", L("s", "m"))), code: "bad-size", message: "m", states: ["open"]);
        var back = Constraints.FromTree(Constraints.ToTree(c)).ShouldNotBeNull();
        back.Facet.ShouldBe("size");
        back.Code.ShouldBe("bad-size");
        back.States.ShouldBe(["open"]);
    }

    // ---- declaration ----

    private static string Yaml(string holds, string fields = "size: {type: string}, ok: {type: boolean}, tags: {type: array, items: {type: string}}") => $$$"""
        roles: [dev]
        parts: { {{{fields}}} }
        types:
          task:
            initial: open
            holds: {{{holds}}}
            states:
              open:
                actions:
                  grow: {roles: dev, do: [{command: set-field, with: {name: size, value: xl}}]}
                  shrink: {roles: dev, do: [{command: set-field, with: {name: size, value: s}}]}
                  done: {roles: dev, to: finished}
              finished: {}
        """;

    [Theory]
    [InlineData("[{schema: {properties: {size: {pattern: \"(\"}}}}]", "invalid-value")]
    [InlineData("[{schema: {properties: {size: {between: 3}}}}]", "invalid-value")]
    [InlineData("[{schema: {properties: {size: {}}}, when: x}]", "unknown-key")]
    [InlineData("[{schema: {properties: {size: {}}}, in: [nowhere]}]", "unknown-state")]
    [InlineData("[{in: [open]}]", "missing-key")]
    [InlineData("[{schema: {properties: {colour: {}}}}]", "undeclared-part")]
    [InlineData("[{schema: {required: [colour]}}]", "undeclared-part")]
    public void A_bad_declaration_is_refused_at_load(string holds, string code) => Refused(Yaml(holds)).Code.ShouldBe(code);

    [Fact]
    public void Facets_is_removed_and_points_at_holds()
    {
        var v = Refused(Yaml("[]").Replace("holds: []", "facets: {tags: {max: 3}}"));
        v.Code.ShouldBe("unsupported");
        v.Message.ShouldContain("holds");
    }

    [Fact]
    public void An_unanchored_pattern_loads_with_a_pattern_unanchored_warning()
    {
        Combined(Yaml("[{schema: {properties: {size: {pattern: \"[a-z]\"}}}}]")).Warnings.ShouldNotBeNull().ShouldContain(w => w.Code == "pattern-unanchored");
        Combined(Yaml("[{schema: {properties: {size: {pattern: \"^[a-z]$\"}}}}]")).Warnings.ShouldNotBeNull().ShouldNotContain(w => w.Code == "pattern-unanchored");
    }

    [Fact]
    public void A_good_declaration_loads_and_is_carried_on_the_definition()
    {
        var def = Combined(Yaml("[{schema: {properties: {size: {enum: [s, m]}}}, code: bad-size, message: pick one, in: [open]}, {schema: {properties: {tags: {maxItems: 3}}}}]"));

        var set = def.Constraints.ShouldNotBeNull().For("task");
        set.Count.ShouldBe(2);
        set[0].Code.ShouldBe("bad-size");
        set[0].States.ShouldBe(["open"]);
        def.ToEngineOptions().Constraints.ShouldBe(def.Constraints);
    }

    // ---- write path ----

    private static Event Do(string trigger) =>
        new("submit", "t", "dev", new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = "a" });

    [Fact]
    public async Task A_write_that_breaks_a_constraint_is_refused_with_its_code_and_nothing_is_written()
    {
        var def = Combined(Yaml("[{schema: {properties: {size: {enum: [s, m]}}}, code: bad-size}]"));
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("t", "open", new Dictionary<string, object?> { ["type"] = "task", ["size"] = "m" }, 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FakeClock()));

        var refused = await engine.Fire(Do("grow"), Ct);

        refused.Violation!.Code.ShouldBe("bad-size");
        (await store.Get("t", Ct))!.Fields["size"].ShouldBe("m");
        (await engine.Fire(Do("shrink"), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task A_constraint_in_states_does_not_block_a_write_in_another_state()
    {
        var def = Combined(Yaml("[{schema: {required: [size]}, in: [finished]}]"));
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("t", "open", new Dictionary<string, object?> { ["type"] = "task" }, 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FakeClock()));

        (await engine.Fire(Do("done"), Ct)).Violation!.Code.ShouldBe("missing-size");
        (await engine.Fire(Do("shrink"), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(Do("done"), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task Audit_lists_stored_items_that_break_their_types_constraints()
    {
        var def = Combined(Yaml("[{schema: {properties: {size: {enum: [s, m]}}}}]"));
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("good", "open", new Dictionary<string, object?> { ["type"] = "task", ["size"] = "s" }, 0));
        store.Seed(new ItemSnapshot("bad", "open", new Dictionary<string, object?> { ["type"] = "task", ["size"] = "xl" }, 0));

        var found = await Constraints.Audit(def.Constraints!, store, Ct);

        found.Select(f => f.ItemId).ShouldBe(["bad"]);
    }

    // ---- part-level keywords: aw-unique, aw-unique-across, aw-message ----

    private static Task<Violation?> CheckType(CombinedDefinition def, ItemSnapshot item, IItemIndex? index = null) =>
        Constraints.CheckAll(def.Constraints!.For("task"), item, index, Ct, def.Constraints.Evaluate);

    [Fact]
    public async Task Aw_unique_refuses_two_entries_sharing_a_property_value()
    {
        var def = Combined(Yaml("[]", "size: {type: string}, notes: {type: array, items: {type: object, properties: {id: {type: string}, text: {type: string} } }, aw-unique: [text]}"));
        Dictionary<string, object?> N(string id, string text) => new() { ["id"] = id, ["text"] = text };

        (await CheckType(def, Item("open", ("type", "task"), ("notes", L(N("a", "x"), N("b", "x")))))).ShouldNotBeNull().Code.ShouldBe("notes-not-unique");
        (await CheckType(def, Item("open", ("type", "task"), ("notes", L(N("a", "x"), N("b", "y")))))).ShouldBeNull();
    }

    [Fact]
    public async Task Aw_unique_across_type_refuses_a_value_another_item_of_the_type_holds()
    {
        var def = Combined(Yaml("[]", "size: {type: string}, key: {type: string, aw-unique-across: type}"));
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("other", "open", new Dictionary<string, object?> { ["type"] = "task", ["key"] = "K1" }, 0));

        (await CheckType(def, Item("open", ("type", "task"), ("key", "K1")), store)).ShouldNotBeNull().Code.ShouldBe("key-not-unique");
        (await CheckType(def, Item("open", ("type", "task"), ("key", "K2")), store)).ShouldBeNull();
    }

    [Fact]
    public async Task Aw_message_words_the_violation_for_its_keyword()
    {
        var def = Combined(Yaml("[{schema: {properties: {size: {enum: [s, m]} } } }]", "size: {type: string, aw-message: {enum: pick s or m}}"));

        var v = await CheckType(def, Item("open", ("type", "task"), ("size", "xl")));

        v.ShouldNotBeNull().Code.ShouldBe("size-not-allowed");
        v.Message.ShouldBe("pick s or m");
    }

    // ---- guards, folds, store support ----

    [Fact]
    public async Task A_holds_guard_is_a_constraint_checked_when_the_move_is_tried()
    {
        var yaml = """
            roles: [dev]
            parts:
              title: {type: string}
              size: {type: string}

            types:
              task:
                initial: open
                states:
                  open:
                    actions:
                      done: {roles: dev, to: finished, if: {holds: {size: {enum: [s, m]}, title: {minLength: 1}}}}
                  finished: {}
            """;
        var def = Combined(yaml);
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("t", "open", new Dictionary<string, object?> { ["type"] = "task", ["size"] = "xl", ["title"] = "x" }, 0));
        store.Seed(new ItemSnapshot("u", "open", new Dictionary<string, object?> { ["type"] = "task", ["size"] = "m", ["title"] = "x" }, 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FakeClock()));

        (await engine.Fire(Do("done"), Ct)).Violation!.Code.ShouldBe("part-invalid");
        (await engine.Fire(new Event("submit", "u", "dev", new Dictionary<string, object?> { ["trigger"] = "done", ["actor"] = "a" }), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task A_refused_move_names_every_failing_guard_at_once()
    {
        var yaml = """
            roles: [dev]
            parts:
              title: {type: string}
              size: {type: string}

            types:
              task:
                initial: open
                states:
                  open:
                    actions:
                      done: {roles: dev, to: finished, if: [{holds: {size: {enum: [s, m]}}}, {holds: {title: {minLength: 1}}}]}
                  finished: {}
            """;
        var def = Combined(yaml);
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("t", "open", new Dictionary<string, object?> { ["type"] = "task", ["size"] = "xl" }, 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FakeClock()));

        var refused = (await engine.Fire(Do("done"), Ct)).Violation!;

        refused.Code.ShouldBe("part-invalid");
        var explained = (await engine.Explain("t", "dev", new Dictionary<string, object?>(), Ct)).Value!.Single().Blockers;
        explained.Count.ShouldBe(2);
        foreach (var blocker in explained) refused.Message.ShouldContain(blocker.Message);
    }

    [Theory]
    [InlineData("{holds: {colour: {minLength: 1}}}", "undeclared-part")]
    [InlineData("{facet: {size: {required: true}}}", "unsupported")]
    public void A_bad_holds_guard_is_refused_at_load(string guard, string code)
    {
        var yaml = $$"""
            roles: [dev]
            parts:
              size: {type: string}
            types:
              task:
                initial: open
                states:
                  open:
                    actions:
                      done: {roles: dev, to: finished, if: {{guard}}}
                  finished: {}
            """;

        Refused(yaml).Code.ShouldBe(code);
    }
}
