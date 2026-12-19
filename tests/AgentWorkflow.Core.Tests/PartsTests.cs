using System.Reflection;
using System.Text.Json;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `parts:`: each part is a JSON Schema 2020-12 plus the closed aw- vocabulary. Checked at load; every written field is a declared part.
public sealed class PartsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static readonly string Schemas = TestSchemas.Folder(("named.json", TestSchemas.Object([], "name")));

    private static ProductYamlLoader Loader() =>
        new(new ICommandSource[] { new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FakeClock()), new EffectCommands(new FakeClock()),
             new LeaseCommands(new FakeClock()), new HierarchyCommands(), new ActivityCriteriaCommands(new FakeClock()), new ScopeCommands(), new GateCommands() }, schemaRoot: Schemas);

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

    private static string Doc(string parts, string root = "", string taskExtra = "") => $$$"""
        roles: [dev]
        {{{root}}}
        parts:
          {{{parts}}}
        types:
          task:
            initial: open
            {{{taskExtra}}}
            states:
              open:
                actions:
                  big: {roles: dev, do: [{command: set-field, with: {name: estimate, value: 8}}]}
                  small: {roles: dev, do: [{command: set-field, with: {name: estimate, value: 2}}]}
                  plan: {roles: dev, output: {children: {items: {types: [task]} } } }
          story:
            initial: open
            states:
              open:
                actions:
                  big: {roles: dev, do: [{command: set-field, with: {name: estimate, value: 8}}]}
        """;

    private const string Basic = "estimate: {type: number}\n  title: {type: string, pattern: \"\\\\S\"}";

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(CombinedDefinition def)
    {
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("t", "open", new Dictionary<string, object?> { [HierarchyFields.Type] = "task" }, 0));
        store.Seed(new ItemSnapshot("s", "open", new Dictionary<string, object?> { [HierarchyFields.Type] = "story" }, 0));
        return (EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FakeClock())), store);
    }

    private static Event Fire(string id, string trigger, Dictionary<string, object?>? output = null) =>
        new("submit", id, "dev", new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = "a", ["output"] = output ?? [] });

    // ---- load ----

    [Fact]
    public void Parts_and_the_label_load_and_are_carried_on_the_definition()
    {
        var def = Combined(Doc(Basic, root: "label: title"));

        def.Parts.ShouldNotBeNull().Parts.Keys.ShouldBe(["estimate", "title"], ignoreOrder: true);
        def.Parts.Label.ShouldBe("title");
        def.ToEngineOptions().Parts.ShouldBe(def.Parts);
    }

    [Theory]
    [InlineData("{type: object, required: [a], properties: {a: {enum: [x, y]}}, additionalProperties: false}")]
    [InlineData("{oneOf: [{type: string}, {type: number}]}")]
    [InlineData("{type: array, items: {type: object, properties: {at: {type: string, format: date-time}}}, maxItems: 3}")]
    public void Any_json_schema_is_a_part_there_is_no_kind_list(string schema) =>
        Combined(Doc(Basic + "\n  extra: " + schema)).Parts!.Declares("extra").ShouldBeTrue();

    [Theory]
    [InlineData("{type: string, aw-colour: red}")]
    [InlineData("{type: array, items: {type: string, aw-link: depends-on}}")]
    [InlineData("{type: string, colour: red}")]
    [InlineData("{type: array, items: {type: object, properties: {n: {type: string}}}, aw-key: id}")]
    [InlineData("{type: array, items: {type: object, properties: {id: {type: string}}}, aw-mint: {key: id, prefix: AC, shorthand: text}}")]
    [InlineData("{type: array, aw-edit: {merge: {by: id}}}")]
    public void An_unknown_or_misplaced_keyword_is_a_load_violation(string schema) =>
        Refused(Doc(Basic + "\n  extra: " + schema)).Code.ShouldBe("invalid-value");

    [Theory]
    [InlineData("\n  extra: {type: string, aw-render: {as: table}}")]
    [InlineData("\n  extra: {type: array, items: {type: string, aw-render: {as: list}}}")]
    [InlineData("\n  extra: {type: string, aw-render: {as: list}}\n  other: {type: string}")]
    public void The_removed_aw_render_keyword_is_refused_wherever_it_appears(string part)
    {
        var refused = Refused(Doc(Basic + part));

        refused.Code.ShouldBe("unsupported");
        refused.Message.ShouldContain("`aw-render` is no longer supported; remove it.");
    }

    [Fact]
    public void The_removed_aw_render_keyword_is_refused_outside_parts()
    {
        var refused = Refused(Doc(Basic, taskExtra: "aw-render: {as: list}"));

        refused.Code.ShouldBe("unsupported");
        refused.Message.ShouldContain("`aw-render` is no longer supported; remove it.");
    }

    [Fact]
    public void Sections_present_resolves_a_part_by_title_or_name()
    {
        var def = Combined(Doc(Basic + "\n  plan: {type: string, contentMediaType: text/plain, title: The Plan}"));

        var displays = PartLayout.Of(def.Parts!).Displays().Value!;
        PartLayout.Find(displays, "The Plan")!.Part.Name.ShouldBe("plan");
        PartLayout.Find(displays, "plan")!.Part.Name.ShouldBe("plan");
        PartLayout.Find(displays, "unknown").ShouldBeNull();
    }

    [Fact]
    public void The_aw_keywords_load_on_a_keyed_list()
    {
        var def = Combined(Doc(Basic + """

              criteria:
                type: array
                items: {type: object, required: [id, text], properties: {id: {type: string}, text: {type: string}}}
                aw-key: id
                aw-mint: {key: id, prefix: AC, shorthand: text}
                aw-edit: {replace: set, append: concat, patch: {upsert-by: id, existing: true}}
            """));

        var part = def.Parts!.Parts["criteria"];
        part.Key.ShouldBe(new PartKey("id"));
        part.Mint.ShouldBe(new PartMint("id", "AC", "text"));
        part.Edit.Modes["patch"].ShouldBe(new PartOperator(PartOperator.Upsert, "id", true));
        part.Edit.Modes["append"].ShouldBe(new PartOperator(PartOperator.Concat));
        PartDisplay.Of(part).Value!.Line!.Template.ShouldBe("{id}: {text}");
        def.Parts.Parts["estimate"].Edit.ShouldBe(PartEdit.Default);
    }

    [Fact]
    public void Replace_by_loads_and_a_bad_key_is_refused()
    {
        const string part = """
              criteria:
                type: array
                items: {type: object, required: [id, text], properties: {id: {type: string}, text: {type: string}}}
                aw-edit: {replace: set, redraft: {replace-by: id, existing: true}}
            """;
        var def = Combined(Doc(Basic + "\n" + part));
        def.Parts!.Parts["criteria"].Edit.Modes["redraft"].ShouldBe(new PartOperator(PartOperator.ReplaceBy, "id", true));

        Refused(Doc(Basic + "\n" + part.Replace("replace-by: id", "replace-by: 5"))).Code.ShouldBe("invalid-value");
        Refused(Doc(Basic + "\n" + part.Replace("replace-by: id", "replace-by: nope"))).Message.ShouldContain("nope");
    }

    [Theory]
    [InlineData("state")]
    [InlineData("parent")]
    [InlineData("claimed-by")]
    [InlineData("log")]
    public void A_system_field_is_never_a_part(string name) =>
        Refused(Doc(Basic + "\n  " + name + ": {type: string}")).Code.ShouldBe("invalid-value");

    [Theory]
    [InlineData("label: nope", "undeclared-part")]
    [InlineData("label: estimate", "invalid-value")]
    public void The_label_is_a_declared_string_part(string root, string code) =>
        Refused(Doc(Basic, root: root)).Code.ShouldBe(code);

    [Theory]
    [InlineData("parts: {size: {maximum: 5}}", "undeclared-part")]
    [InlineData("parts: {estimate: {maximum: 5, aw-link: x}}", "invalid-value")]
    public void A_type_refines_only_declared_parts_with_draft_keywords(string taskExtra, string code) =>
        Refused(Doc(Basic, taskExtra: taskExtra)).Code.ShouldBe(code);

    [Fact]
    public void An_undeclared_scratch_field_is_refused_at_load()
    {
        var v = Refused(Doc("title: {type: string}"));

        v.Code.ShouldBe("undeclared-part");
        v.Message.ShouldContain("estimate");
    }

    [Fact]
    public void A_bind_to_an_undeclared_part_is_refused() =>
        Refused(Doc("estimate: {type: number}").Replace("output: {children: {items: {types: [task]} } }", "output: {schema: named.json, bind: {name: title}}")).Code.ShouldBe("undeclared-part");

    [Theory]
    [InlineData("fields: {estimate: number}")]
    [InlineData("criteria: {section: Acceptance Criteria}")]
    public void Root_fields_and_criteria_are_removed_with_a_pointer_to_parts(string root)
    {
        var v = Refused(Doc(Basic, root: root));

        v.Code.ShouldBe("unsupported");
        v.Message.ShouldContain("parts:");
        v.Message.ShouldContain("convert-workflow.ps1");
    }

    // ---- value shapes (the anyOf a shorthand part compiles to) ----

    [Fact]
    public async Task A_written_value_in_neither_shape_of_a_part_is_one_collapsed_problem_and_one_in_a_shape_is_stored()
    {
        const string shapes = "estimate: {anyOf: [{type: string}, {type: object}]}";
        var (engine, store) = World(Combined(Doc(shapes).Replace("value: 2", "value: x")));

        var refused = await engine.Fire(Fire("t", "big"), Ct);
        var accepted = await engine.Fire(Fire("t", "small"), Ct);

        refused.Violation!.Code.ShouldBe("invalid-part");
        refused.Violation.Message.ShouldBe("$.estimate: fits none of its accepted shapes: Expected type(s): 'String' but actual is 'Number' | Expected type(s): 'Object' but actual is 'Number'");
        accepted.IsOk.ShouldBeTrue($"{accepted.Violation?.Code}: {accepted.Violation?.Message}");
        (await store.Get("t", Ct))!.Fields["estimate"].ShouldBe("x");
    }

    // ---- run time ----

    [Fact]
    public async Task A_written_value_is_checked_against_its_part_and_the_types_refinement()
    {
        var (engine, store) = World(Combined(Doc(Basic, taskExtra: "parts: {estimate: {maximum: 5}}")));

        var refused = await engine.Fire(Fire("t", "big"), Ct);
        refused.Violation!.Code.ShouldBe("invalid-part");
        refused.Violation.Message.ShouldStartWith("$.estimate");
        (await store.Get("t", Ct))!.Fields.ContainsKey("estimate").ShouldBeFalse();

        (await engine.Fire(Fire("t", "small"), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(Fire("s", "big"), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task A_child_field_that_is_not_a_part_is_refused_by_the_planner()
    {
        var (engine, store) = World(Combined(Doc(Basic)));
        Dictionary<string, object?> Child(string field) => new() { ["key"] = "a", ["type"] = "task", ["title"] = "A", [field] = "red" };

        var refused = await engine.Fire(Fire("t", "plan", new() { ["items"] = new List<object?> { Child("colour") } }), Ct);

        refused.Violation!.Code.ShouldBe("undeclared-part");
        refused.Violation.Message.ShouldContain("colour");
        (await store.Get("t.a", Ct)).ShouldBeNull();
    }

    // ---- drift ----

    private static JsonElement Vocabulary()
    {
        var asm = typeof(PartSet).Assembly;
        var name = asm.GetManifestResourceNames().Single(n => n.EndsWith("agentworkflow.json", StringComparison.Ordinal));
        using var stream = asm.GetManifestResourceStream(name)!;
        return JsonDocument.Parse(stream).RootElement.Clone();
    }

    private static JsonElement Published()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "schemas", "agentworkflow-workflow.schema.json"))) dir = dir.Parent;
        dir.ShouldNotBeNull("schemas/agentworkflow-workflow.schema.json not found above the test output");
        return JsonDocument.Parse(File.ReadAllText(Path.Combine(dir.FullName, "schemas", "agentworkflow-workflow.schema.json"))).RootElement.Clone();
    }

    private static string[] Keys(JsonElement obj) => [.. obj.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];

    private static string[] LoaderKeys(string field) =>
        [.. ((string[])typeof(ProductYamlLoader).GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Order(StringComparer.Ordinal)];

    [Fact]
    public void Every_vocabulary_keyword_has_a_reader_and_every_reader_a_keyword() =>
        Keys(Vocabulary().GetProperty("properties")).ShouldBe([.. PartVocabulary.Readers.Keys.Order(StringComparer.Ordinal)]);

    [Fact]
    public void The_published_part_schema_carries_the_vocabulary()
    {
        var part = Published().GetProperty("$defs").GetProperty("part");

        part.GetProperty("properties").GetRawText().Replace(" ", "").Replace("\n", "").Replace("\r", "")
            .ShouldBe(Vocabulary().GetProperty("properties").GetRawText().Replace(" ", "").Replace("\n", "").Replace("\r", ""));
        part.GetProperty("propertyNames").GetProperty("anyOf")[1].GetProperty("enum").EnumerateArray().Select(e => e.GetString()!).Order(StringComparer.Ordinal)
            .ShouldBe(PartVocabulary.Readers.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_published_root_and_type_keys_match_the_loader()
    {
        var schema = Published();

        Keys(schema.GetProperty("properties")).ShouldBe(LoaderKeys("MetaKeys"));
        Keys(schema.GetProperty("$defs").GetProperty("type").GetProperty("properties")).ShouldBe(LoaderKeys("TypeKeys"));
    }

    [Fact]
    public void The_published_schema_refuses_the_system_fields_as_parts() =>
        Published().GetProperty("properties").GetProperty("parts").GetProperty("propertyNames").GetProperty("not").GetProperty("enum")
            .EnumerateArray().Select(e => e.GetString()!).Order(StringComparer.Ordinal).ShouldBe(SystemParts.Names.Order(StringComparer.Ordinal));
}
