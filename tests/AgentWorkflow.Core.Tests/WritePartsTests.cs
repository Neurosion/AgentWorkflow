using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Schema-bound output: a move schema property named after a declared part writes that part with mode replace;
// `bind:` sets an alias, another aw-edit mode, or (null) keeps a part-named property as move data. The loader lowers the binds to
// one write-parts call whose operators (set, concat, union, upsert-by, mint, shorthand) name no part. Every write is re-checked
// against the type's constraints.
public sealed class WritePartsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private const string Doc = """
        roles: [dev]
        label: title
        parts:
          description: {type: string}
          estimate: {type: number}
          urgent: {type: boolean}
          links: {type: object, additionalProperties: {type: array, items: {type: string}}}
          summary: {type: string, contentMediaType: text/plain, title: Summary}
          depends-on: {type: array, items: {type: string}, aw-link: depends-on}
          title: {type: string, pattern: "\\S", title: Title}
          tags: {type: array, items: {type: string}, uniqueItems: true, aw-edit: {replace: set, append: union}}
          criteria:
            title: Acceptance Criteria
            type: array
            items:
              type: object
              additionalProperties: false
              required: [id, text]
              properties: {id: {type: string, pattern: "^AC[1-9][0-9]*$"}, text: {type: string, pattern: "\\S"}}
            aw-key: id
            aw-mint: {key: id, prefix: AC, shorthand: text}
            aw-edit: {replace: set, append: concat, patch: {upsert-by: id, existing: true}, redraft: {replace-by: id, existing: true}, loose: {replace-by: id}}

        types:
          task:
            initial: todo
            holds: [{schema: {properties: {criteria: {maxItems: 3} } } }]
            states:
              todo:
                actions:
                  rewrite: {roles: dev, output: {schema: rewrite.json}}
                  add-criteria: {roles: dev, output: {schema: criteria.json, bind: {criteria: {mode: append}}}}
                  fix-criteria: {roles: dev, output: {schema: criteria.json, bind: {criteria: {mode: patch}}}}
                  redraft-criteria: {roles: dev, output: {schema: criteria.json, bind: {criteria: {mode: redraft}}}}
                  loose-criteria: {roles: dev, output: {schema: criteria.json, bind: {criteria: {mode: loose}}}}
                  add-ac: {roles: dev, output: {schema: ac.json, bind: {ac: {part: criteria, mode: append}}}}
                  tag: {roles: dev, output: {schema: tags.json, bind: {tags: {mode: append}}}}
                  retag: {roles: dev, output: {schema: tags.json}}
                  amend: {roles: dev, to: todo, output: {schema: amend.json}}
                  note: {roles: dev, output: {schema: note.json, bind: {description: null}}}
                  go: {roles: dev, to: done}
              done: {}
        """;

    private static readonly string Schemas = TestSchemas.Folder(
        ("rewrite.json", TestSchemas.Object([], "description", "criteria", "estimate", "urgent")),
        ("criteria.json", TestSchemas.Object([], "criteria")),
        ("ac.json", TestSchemas.Object([], "ac")),
        ("tags.json", TestSchemas.Object([], "tags")),
        ("amend.json", TestSchemas.Object([], "title", "criteria")),
        ("note.json", TestSchemas.Object([], "description", "summary", "depends-on")),
        ("any.json", TestSchemas.Object([], "description", "criteria", "tags", "p")),
        ("open.json", """{"type": "object", "properties": {"description": {}}}"""));

    private static ProductYamlLoader Loader() =>
        new(new ICommandSource[] { new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FakeClock()), new EffectCommands(new FakeClock()),
             new LeaseCommands(new FakeClock()), new HierarchyCommands(), new ActivityCriteriaCommands(new FakeClock()), new ScopeCommands(), new GateCommands() },
            schemaRoot: Schemas);

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(string yaml = Doc)
    {
        var r = Loader().LoadCombined(yaml);
        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("t", "todo", new Dictionary<string, object?> { [HierarchyFields.Type] = "task" }, 0));
        store.Seed(new ItemSnapshot("u", "todo", new Dictionary<string, object?> { [HierarchyFields.Type] = "task" }, 0));
        return (EngineRig.Create(store, r.Value!.Registry, r.Value.Actions, r.Value.ToEngineOptions(new FakeClock())), store);
    }

    private static Event Submit(string trigger, params (string, object?)[] output) =>
        new("submit", "t", "dev", new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = "d", ["output"] = output.ToDictionary(p => p.Item1, p => p.Item2) });

    private static List<object?> L(params object?[] v) => [.. v];

    private static Dictionary<string, object?> M(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static async Task<ItemSnapshot> Current(InMemoryStateStore store) => (await store.Get("t", Ct))!;

    private sealed record Criterion(string Id, string Text);

    private static List<Criterion> Criteria_(ItemSnapshot i) =>
        i.Fields.GetValueOrDefault("criteria") is IEnumerable<object?> list
            ? [.. list.Cast<IReadOnlyDictionary<string, object?>>().Select(e => new Criterion((string)e["id"]!, (string)e["text"]!))]
            : [];

    [Fact]
    public async Task A_property_absent_from_the_output_writes_nothing()
    {
        var (engine, store) = World();

        var without = await engine.Fire(Submit("amend", ("criteria", L("one"))), Ct);

        without.IsOk.ShouldBeTrue(without.Violation?.Code + ": " + without.Violation?.Message);
        Criteria_(await Current(store)).ShouldBe([new("AC1", "one")]);
        (await Current(store)).Fields.ContainsKey("title").ShouldBeFalse();
        (await engine.Fire(Submit("amend", ("title", "New title"), ("criteria", L("two"))), Ct)).IsOk.ShouldBeTrue();
        var after = await Current(store);
        after.Fields["title"].ShouldBe("New title");
        Criteria_(after).ShouldBe([new("AC2", "two")]);
    }

    [Fact]
    public async Task A_value_the_part_schema_refuses_blocks_the_move()
    {
        var (engine, store) = World();

        (await engine.Fire(Submit("amend", ("title", "  "), ("criteria", L("one"))), Ct)).IsOk.ShouldBeFalse();
        (await engine.Fire(Submit("rewrite", ("estimate", "many")), Ct)).IsOk.ShouldBeFalse();
        (await engine.Fire(Submit("rewrite", ("urgent", "yes")), Ct)).IsOk.ShouldBeFalse();
        (await engine.Fire(Submit("add-criteria", ("criteria", L(""))), Ct)).IsOk.ShouldBeFalse();
        var item = await Current(store);
        item.Fields.ContainsKey("estimate").ShouldBeFalse();
        Criteria_(item).ShouldBeEmpty();
    }

    [Fact]
    public async Task Set_then_concat_then_upsert_across_actions_with_no_state_change()
    {
        var (engine, store) = World();

        (await engine.Fire(Submit("rewrite", ("description", "first draft"), ("estimate", 3L), ("urgent", true), ("criteria", L("one", "two"))), Ct)).IsOk.ShouldBeTrue();
        var after = await Current(store);
        after.State.ShouldBe("todo");
        after.Fields["description"].ShouldBe("first draft");
        after.Fields["estimate"].ShouldBe(3L);
        after.Fields["urgent"].ShouldBe(true);
        Criteria_(after).ShouldBe([new("AC1", "one"), new("AC2", "two")]);

        (await engine.Fire(Submit("add-criteria", ("criteria", L("three"))), Ct)).IsOk.ShouldBeTrue();
        var added = await Current(store);
        Criteria_(added).ShouldBe([new("AC1", "one"), new("AC2", "two"), new("AC3", "three")]);
        added.Fields["description"].ShouldBe("first draft");

        (await engine.Fire(Submit("fix-criteria", ("criteria", L(M(("id", "AC2"), ("text", "two, reworded"))))), Ct)).IsOk.ShouldBeTrue();
        Criteria_(await Current(store)).ShouldBe([new("AC1", "one"), new("AC2", "two, reworded"), new("AC3", "three")]);
    }

    [Fact]
    public async Task An_alias_writes_the_part_it_names()
    {
        var (engine, store) = World();

        (await engine.Fire(Submit("add-ac", ("ac", L("one"))), Ct)).IsOk.ShouldBeTrue();

        Criteria_(await Current(store)).ShouldBe([new("AC1", "one")]);
    }

    [Fact]
    public async Task Only_schema_properties_are_accepted()
    {
        var (engine, store) = World();

        (await engine.Fire(Submit("add-criteria", ("criteria", L("a")), ("description", "sneaky")), Ct)).IsOk.ShouldBeFalse();

        (await Current(store)).Fields.ContainsKey("description").ShouldBeFalse();
    }

    [Fact]
    public async Task An_unbound_part_named_property_is_move_data()
    {
        var (engine, store) = World();

        (await engine.Fire(Submit("note", ("description", "not stored")), Ct)).IsOk.ShouldBeTrue();

        (await Current(store)).Fields.ContainsKey("description").ShouldBeFalse();
    }

    [Fact]
    public async Task Constraints_are_rechecked_on_every_write()
    {
        var (engine, store) = World();
        (await engine.Fire(Submit("rewrite", ("criteria", L("1", "2", "3"))), Ct)).IsOk.ShouldBeTrue();
        var refused = await engine.Fire(Submit("add-criteria", ("criteria", L("4"))), Ct);
        refused.IsOk.ShouldBeFalse();
        refused.Violation!.Code.ShouldBe("too-many-criteria");
        Criteria_(await Current(store)).Count.ShouldBe(3);
    }

    [Fact]
    public async Task Minted_ids_are_never_reused_after_a_set()
    {
        var (engine, store) = World();
        await engine.Fire(Submit("rewrite", ("criteria", L("a", "b"))), Ct);
        await engine.Fire(Submit("rewrite", ("criteria", L("c"))), Ct);
        Criteria_(await Current(store)).Select(c => c.Id).ShouldBe(["AC3"]);
        await engine.Fire(Submit("rewrite", ("criteria", L(M(("id", "AC1"), ("text", "kept id")), "new"))), Ct);
        Criteria_(await Current(store)).ShouldBe([new("AC1", "kept id"), new("AC4", "new")]);
    }

    [Fact]
    public async Task A_key_used_twice_is_refused()
    {
        var (engine, store) = World();

        var r = await engine.Fire(Submit("rewrite", ("criteria", L(M(("id", "AC1"), ("text", "a")), M(("id", "AC1"), ("text", "b"))))), Ct);

        r.Violation!.Code.ShouldBe("invalid-edit");
        Criteria_(await Current(store)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Upsert_with_existing_needs_a_known_key()
    {
        var (engine, _) = World();
        await engine.Fire(Submit("add-criteria", ("criteria", L("a"))), Ct);

        var r = await engine.Fire(Submit("fix-criteria", ("criteria", L(M(("id", "AC9"), ("text", "x"))))), Ct);

        r.Violation!.Code.ShouldBe("unknown-id");
        r.Violation.Message.ShouldContain("AC9");
    }

    private static async Task<(PlanningEngine Engine, InMemoryStateStore Store)> Seeded()
    {
        var (engine, store) = World();
        await engine.Fire(Submit("add-criteria", ("criteria", L("a", "b", "c"))), Ct);
        return (engine, store);
    }

    [Fact]
    public async Task Redraft_keeps_given_ids_and_replaces_text()
    {
        var (engine, store) = await Seeded();

        var r = await engine.Fire(Submit("redraft-criteria", ("criteria", L(M(("id", "AC1"), ("text", "a")), M(("id", "AC2"), ("text", "b2"))))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        Criteria_(await Current(store)).ShouldBe([new("AC1", "a"), new("AC2", "b2")]);
    }

    [Fact]
    public async Task Redraft_with_an_unknown_id_is_refused_and_writes_nothing()
    {
        var (engine, store) = await Seeded();

        var r = await engine.Fire(Submit("redraft-criteria", ("criteria", L(M(("id", "AC1"), ("text", "a")), M(("id", "AC9"), ("text", "x"))))), Ct);

        r.Violation!.Code.ShouldBe("unknown-id");
        r.Violation.Message.ShouldBe("'criteria' has no entry 'AC9'.");
        Criteria_(await Current(store)).ShouldBe([new("AC1", "a"), new("AC2", "b"), new("AC3", "c")]);
    }

    [Fact]
    public async Task Redraft_naming_an_id_twice_is_refused_and_writes_nothing()
    {
        var (engine, store) = await Seeded();

        var r = await engine.Fire(Submit("redraft-criteria", ("criteria", L(M(("id", "AC2"), ("text", "b")), M(("id", "AC2"), ("text", "b2"))))), Ct);

        r.Violation!.Code.ShouldBe("invalid-edit");
        r.Violation.Message.ShouldContain("AC2");
        Criteria_(await Current(store)).ShouldBe([new("AC1", "a"), new("AC2", "b"), new("AC3", "c")]);
    }

    [Fact]
    public async Task Redraft_with_a_bad_id_later_in_the_list_writes_nothing()
    {
        var (engine, store) = await Seeded();

        var r = await engine.Fire(Submit("redraft-criteria", ("criteria", L(M(("id", "AC1"), ("text", "a")), "new", M(("id", "AC7"), ("text", "x"))))), Ct);

        r.Violation!.Code.ShouldBe("unknown-id");
        r.Violation.Message.ShouldContain("AC7");
        Criteria_(await Current(store)).Select(c => c.Id).ShouldBe(["AC1", "AC2", "AC3"]);
    }

    private static Event Redraft(params object?[] criteria) => Submit("redraft-criteria", ("criteria", L(criteria)));

    private static Dictionary<string, object?> Ac(string id, string text) => M(("id", id), ("text", text));

    [Fact]
    public async Task Redraft_restores_a_removed_id_at_or_below_the_high_water()
    {
        var (engine, store) = await Seeded();
        (await engine.Fire(Redraft(Ac("AC1", "a")), Ct)).IsOk.ShouldBeTrue();

        var r = await engine.Fire(Redraft(Ac("AC1", "a"), Ac("AC3", "c again")), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        var item = await Current(store);
        Criteria_(item).ShouldBe([new("AC1", "a"), new("AC3", "c again")]);
        MintedOf(item, "criteria").ShouldBe(3L);
    }

    [Fact]
    public async Task Redraft_refuses_the_id_just_above_the_high_water()
    {
        var (engine, store) = await Seeded();
        (await engine.Fire(Redraft(Ac("AC1", "a")), Ct)).IsOk.ShouldBeTrue();

        var r = await engine.Fire(Redraft(Ac("AC1", "a"), Ac("AC4", "never held")), Ct);

        r.Violation!.Code.ShouldBe("unknown-id");
        r.Violation.Message.ShouldContain("AC4");
        Criteria_(await Current(store)).ShouldBe([new("AC1", "a")]);
        MintedOf(await Current(store), "criteria").ShouldBe(3L);
    }

    [Fact]
    public async Task Redraft_after_a_restore_still_mints_above_the_high_water()
    {
        var (engine, store) = await Seeded();
        (await engine.Fire(Redraft(Ac("AC1", "a")), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(Redraft(Ac("AC1", "a"), Ac("AC2", "b")), Ct)).IsOk.ShouldBeTrue();

        (await engine.Fire(Redraft(Ac("AC1", "a"), Ac("AC2", "b"), "new"), Ct)).IsOk.ShouldBeTrue();

        Criteria_(await Current(store)).Select(c => c.Id).ShouldBe(["AC1", "AC2", "AC4"]);
    }

    [Fact]
    public async Task A_legacy_item_without_minted_refuses_an_id_above_its_held_ids()
    {
        var (engine, store) = World();
        var seeded = (await Current(store)).Fields.ToDictionary(p => p.Key, p => p.Value);
        seeded["criteria"] = L(Ac("AC1", "a"), Ac("AC2", "b"));
        store.Seed(new ItemSnapshot("t", "todo", seeded, 0));

        var r = await engine.Fire(Redraft(Ac("AC1", "a"), Ac("AC3", "x")), Ct);

        r.Violation!.Code.ShouldBe("unknown-id");
        Criteria_(await Current(store)).Select(c => c.Id).ShouldBe(["AC1", "AC2"]);
    }

    [Theory]
    [InlineData("ac1")]
    [InlineData("AC")]
    [InlineData("AC01")]
    [InlineData("AC-1")]
    public async Task Redraft_refuses_an_id_that_is_not_in_the_minted_form(string id)
    {
        var (engine, store) = await Seeded();

        var r = await engine.Fire(Redraft(Ac("AC1", "a"), Ac(id, "x")), Ct);

        r.IsOk.ShouldBeFalse();
        Criteria_(await Current(store)).Select(c => c.Id).ShouldBe(["AC1", "AC2", "AC3"]);
    }

    [Fact]
    public async Task Redraft_dropping_the_top_id_never_reissues_it()
    {
        var (engine, store) = await Seeded();

        (await engine.Fire(Submit("redraft-criteria", ("criteria", L(M(("id", "AC1"), ("text", "a")), M(("id", "AC2"), ("text", "b"))))), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(Submit("redraft-criteria", ("criteria", L(M(("id", "AC1"), ("text", "a")), M(("id", "AC2"), ("text", "b")), "n"))), Ct)).IsOk.ShouldBeTrue();

        Criteria_(await Current(store)).Select(c => c.Id).ShouldBe(["AC1", "AC2", "AC4"]);
    }

    [Fact]
    public async Task Full_replace_with_unkeyed_entries_mints_above_every_id_ever_held()
    {
        var (engine, store) = await Seeded();

        (await engine.Fire(Submit("redraft-criteria", ("criteria", L("x", "y", "z"))), Ct)).IsOk.ShouldBeTrue();

        var item = await Current(store);
        Criteria_(item).Select(c => c.Id).ShouldBe(["AC4", "AC5", "AC6"]);
        ((IReadOnlyDictionary<string, object?>)item.Fields["minted"]!)["criteria"].ShouldBe(6L);
    }

    [Fact]
    public async Task A_legacy_item_without_minted_falls_back_to_the_held_ids()
    {
        var (engine, store) = World();
        var seeded = (await Current(store)).Fields.ToDictionary(p => p.Key, p => p.Value);
        seeded["criteria"] = L(M(("id", "AC1"), ("text", "a")), M(("id", "AC2"), ("text", "b")));
        store.Seed(new ItemSnapshot("t", "todo", seeded, 0));

        (await engine.Fire(Submit("redraft-criteria", ("criteria", L(M(("id", "AC1"), ("text", "a")), M(("id", "AC2"), ("text", "b")), "n"))), Ct)).IsOk.ShouldBeTrue();

        var item = await Current(store);
        Criteria_(item).Last().Id.ShouldBe("AC3");
        ((IReadOnlyDictionary<string, object?>)item.Fields["minted"]!)["criteria"].ShouldBe(3L);
    }

    private static long MintedOf(ItemSnapshot item, string part) => (long)((IReadOnlyDictionary<string, object?>)item.Fields["minted"]!)[part]!;

    [Fact]
    public async Task Redraft_mints_a_new_entry_above_the_top_and_records_it_in_minted()
    {
        var (engine, store) = await Seeded();

        (await engine.Fire(Submit("redraft-criteria", ("criteria", L(M(("id", "AC1"), ("text", "a")), M(("id", "AC2"), ("text", "b")), "d"))), Ct)).IsOk.ShouldBeTrue();

        var item = await Current(store);
        Criteria_(item).ShouldBe([new("AC1", "a"), new("AC2", "b"), new("AC4", "d")]);
        MintedOf(item, "criteria").ShouldBe(4L);
    }

    [Fact]
    public async Task The_first_mint_on_an_item_without_minted_starts_at_one()
    {
        var (engine, store) = World();

        (await engine.Fire(Submit("add-criteria", ("criteria", L("p", "q"))), Ct)).IsOk.ShouldBeTrue();

        var item = await Current(store);
        Criteria_(item).ShouldBe([new("AC1", "p"), new("AC2", "q")]);
        MintedOf(item, "criteria").ShouldBe(2L);
    }

    [Fact]
    public async Task Minting_leaves_the_high_water_of_other_parts_alone()
    {
        var (engine, store) = World();
        var seeded = (await Current(store)).Fields.ToDictionary(p => p.Key, p => p.Value);
        seeded["criteria"] = L(M(("id", "AC1"), ("text", "a")), M(("id", "AC2"), ("text", "b")), M(("id", "AC3"), ("text", "c")));
        seeded["minted"] = new Dictionary<string, object?> { ["criteria"] = 3L, ["other"] = 7L };
        store.Seed(new ItemSnapshot("t", "todo", seeded, 0));

        (await engine.Fire(Submit("redraft-criteria", ("criteria", L(M(("id", "AC1"), ("text", "a")), "n"))), Ct)).IsOk.ShouldBeTrue();

        var item = await Current(store);
        MintedOf(item, "criteria").ShouldBe(4L);
        MintedOf(item, "other").ShouldBe(7L);
    }

    [Fact]
    public async Task A_write_without_a_mint_bind_leaves_minted_alone()
    {
        var (engine, store) = await Seeded();
        var before = (await Current(store)).Fields["minted"];

        (await engine.Fire(Submit("tag", ("tags", L("a"))), Ct)).IsOk.ShouldBeTrue();

        (await Current(store)).Fields["minted"].ShouldBe(before);
    }

    [Fact]
    public async Task Replace_by_without_existing_takes_an_unknown_key_as_given()
    {
        var (engine, store) = await Seeded();

        var r = await engine.Fire(Submit("loose-criteria", ("criteria", L(M(("id", "AC1"), ("text", "a")), M(("id", "AC9"), ("text", "x"))))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        Criteria_(await Current(store)).ShouldBe([new("AC1", "a"), new("AC9", "x")]);
    }

    [Fact]
    public async Task Union_adds_only_new_entries_and_set_replaces()
    {
        var (engine, store) = World();
        await engine.Fire(Submit("tag", ("tags", L("a", "b"))), Ct);
        await engine.Fire(Submit("tag", ("tags", L("b", "c"))), Ct);
        (await Current(store)).Fields["tags"].ShouldBe(L("a", "b", "c"));
        await engine.Fire(Submit("retag", ("tags", L("z"))), Ct);
        (await Current(store)).Fields["tags"].ShouldBe(L("z"));
    }

    [Fact]
    public async Task A_markdown_part_is_a_section_and_a_link_part_links_existing_items()
    {
        var (engine, store) = World();

        var r = await engine.Fire(Submit("note", ("summary", "the gist"), ("depends-on", L("u"))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        var item = await Current(store);
        item.Fields.GetValueOrDefault("summary").ShouldBe("the gist");
        item.Read<Relations>().Value!.Targets("depends-on").ShouldBe(["u"]);
        var missing = await engine.Fire(Submit("note", ("depends-on", L("ghost"))), Ct);
        missing.Violation!.Code.ShouldBe("not-found");
        missing.Violation.Message.ShouldContain("ghost");
    }

    [Theory]
    [InlineData("{schema: any.json, bind: {nope: description}}", "invalid-value", "not a property of the move schema")]
    [InlineData("{schema: any.json, bind: {p: nope}}", "undeclared-part", "nope")]
    [InlineData("{schema: any.json, bind: {description: {mode: append}}}", "invalid-value", "aw-edit offers: replace")]
    [InlineData("{schema: any.json, bind: {tags: {mode: patch}}}", "invalid-value", "aw-edit offers: replace, append")]
    [InlineData("{schema: any.json, bind: {p: priority}}", "invalid-value", "system field")]
    [InlineData("{schema: any.json, bind: {p: description}}", "invalid-value", "both bind part 'description'")]
    [InlineData("{schema: open.json}", "invalid-value", "additionalProperties")]
    [InlineData("{bind: {description: null}}", "invalid-value", "bind needs a schema")]
    [InlineData("{title: true}", "unsupported", "removed")]
    [InlineData("{sections: {summary: Summary}}", "unsupported", "removed")]
    [InlineData("{edit: {criteria: append}}", "unsupported", "removed")]
    [InlineData("{relations: [depends-on]}", "unsupported", "removed")]
    public void A_bad_output_declaration_is_refused_at_load(string output, string code, string message)
    {
        var yaml = Doc.Replace("go: {roles: dev, to: done}", "go: {roles: dev, to: done}\n          bad: {roles: dev, output: " + output + "}");
        var r = Loader().LoadCombined(yaml);
        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe(code);
        r.Violation.Message.ShouldContain(message);
    }
}
