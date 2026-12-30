using System.Text.Json;
using System.Text.RegularExpressions;
using Json.Schema;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Definitions;
using AgentWorkflow.Tests.Architecture;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Flows;

// The export model and its JSON writer over loaded definitions: what is in the document, in which order, in which bytes.
public sealed class WorkflowExportTests
{
    internal static readonly string Root = SourceTree.Root;
    internal static readonly string Fixtures = Path.Combine(Root, "tests", "fixtures", "workflow-export");

    internal static CombinedDefinition Load(string path)
    {
        var loaded = EngineWorld.Load(path, catalog: AgentWorkflow.Core.Tests.SampleRepo.Catalog());
        return loaded.IsOk ? loaded.Value! : throw new InvalidOperationException($"{path}: {loaded.Violation!.Message}");
    }

    internal static ExportSource SourceOf(string path) => new(Path.GetFileName(path), File.ReadAllText(path).ReplaceLineEndings("\n"));

    internal static WorkflowExportDocument Document(string path) =>
        WorkflowExport.Of(Load(path), Path.GetFileName(path).Split('.')[0], SourceOf(path));

    internal static string Export(string path) => WorkflowExportJson.Serialize(Document(path));

    private static readonly string ExplainPath = Path.Combine(Fixtures, "explain.workflow.yaml");

    private static JsonElement Explain() => JsonDocument.Parse(Export(ExplainPath)).RootElement;

    private static JsonElement Named(JsonElement list, string name) => list.EnumerateArray().Single(e => e.GetProperty("name").GetString() == name);

    private static JsonElement Move(JsonElement doc, string type, string state, string trigger) =>
        Named(Named(doc.GetProperty("types"), type).GetProperty("states"), state).GetProperty("moves").EnumerateArray()
            .Single(m => m.GetProperty("trigger").GetString() == trigger);

    // TC-C1
    [Fact]
    public void The_kanban_sample_exports_to_the_golden_file()
    {
        var golden = File.ReadAllText(Path.Combine(Fixtures, "kanban.golden.json")).ReplaceLineEndings("\n");

        Export(Path.Combine(Root, "samples", "kanban.workflow.yaml")).ShouldBe(golden);
    }

    // TC-C3
    [Fact]
    public void Every_explanation_string_of_the_definition_is_exported_at_its_path()
    {
        var doc = Explain();

        doc.GetProperty("workflow").GetProperty("id").GetString().ShouldBe("Explain (Fixture)");
        var title = Named(doc.GetProperty("parts"), "title");
        title.GetProperty("title").GetString().ShouldBe("Title <script>&'");
        title.GetProperty("description").GetString().ShouldBe("The short name of the item, Größe included.");
        title.GetProperty("schema").GetProperty("aw-message").GetProperty("pattern").GetString().ShouldBe("Title must not be blank.");
        title.GetProperty("schema").GetProperty("description").GetString().ShouldBe("The short name of the item, Größe included.");
        var task = Named(doc.GetProperty("types"), "task");
        task.GetProperty("partRefinements").EnumerateArray().Single().GetProperty("schema").GetProperty("description").GetString()
            .ShouldBe("Tasks stay under 14 points.");
        var create = task.GetProperty("create").GetProperty("output").GetProperty("schema");
        create.GetProperty("title").GetString().ShouldBe("Create a task");
        create.GetProperty("description").GetString().ShouldBe("What a dev files to start a task.");
        create.GetProperty("properties").GetProperty("title").GetProperty("allOf")[0].GetProperty("title").GetString().ShouldBe("Task title");
        create.GetProperty("properties").GetProperty("title").GetProperty("allOf")[0].GetProperty("description").GetString().ShouldBe("One line naming the work.");
        var review = Move(doc, "task", "working", "review").GetProperty("output").GetProperty("schema");
        review.GetProperty("title").GetString().ShouldBe("Ask for review");
        review.GetProperty("description").GetString().ShouldBe("What a dev sends when the work is ready.");
        review.GetProperty("properties").GetProperty("items").GetProperty("title").GetString().ShouldBe("Flags");
        review.GetProperty("properties").GetProperty("items").GetProperty("description").GetString().ShouldBe("Questions the reviewer should look at first.");
    }

    // TC-C4
    [Fact]
    public void Every_type_state_move_and_role_of_the_loaded_definition_is_exported_in_order()
    {
        var path = Path.Combine(Root, "samples", "agentworkflow.workflow.yaml");
        var def = Load(path);
        var doc = JsonDocument.Parse(Export(path)).RootElement;

        doc.GetProperty("types").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ShouldBe(def.Reads!.Stages.Keys);
        foreach (var (type, states) in def.Reads.Stages)
        {
            var exported = Named(doc.GetProperty("types"), type).GetProperty("states");
            exported.EnumerateArray().Select(s => s.GetProperty("name").GetString()).ShouldBe(states.Keys);
            foreach (var state in states.Keys)
            {
                var expected = def.Actions.Where(a => (a.Type is null || a.Type == type) && a.From == state).Select(ActionFacts.Trigger);
                Named(exported, state).GetProperty("moves").EnumerateArray().Select(m => m.GetProperty("trigger").GetString()).ShouldBe(expected);
            }
        }

        var roles = def.Actions.SelectMany(a => a.Roles).Concat(def.Reads.Access!.Declared).Where(r => r != "system").Distinct().Order(StringComparer.Ordinal);
        doc.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ShouldBe(roles);
    }

    // TC-C5
    [Fact]
    public void Moves_carry_claim_event_stay_return_and_filing_facts()
    {
        var doc = Explain();

        var start = Move(doc, "task", "open", "start");
        start.GetProperty("claim").GetProperty("lease").GetString().ShouldBe("7200s");
        start.TryGetProperty("on", out _).ShouldBeFalse();
        var expire = Move(doc, "task", "working", "lease-expired");
        expire.GetProperty("on").GetString().ShouldBe("lease-expired");
        expire.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ShouldBe(["system"]);
        Move(doc, "task", "working", "note").TryGetProperty("to", out _).ShouldBeFalse();
        Move(doc, "task", "in-review", "send-back").GetProperty("returns").GetBoolean().ShouldBeTrue();
        Move(doc, "task", "working", "review").GetProperty("output").GetProperty("files").EnumerateArray().Select(f => f.GetString()).ShouldBe(["flag"]);
        Move(doc, "task", "in-review", "approve").TryGetProperty("returns", out _).ShouldBeFalse();
        Move(doc, "task", "in-review", "approve").TryGetProperty("claim", out _).ShouldBeFalse();
    }

    // TC-C6
    [Fact]
    public void Stage_context_is_exported_on_claim_moves_only()
    {
        var doc = Explain();

        var reads = Move(doc, "task", "open", "start").GetProperty("claim").GetProperty("reads").EnumerateArray().Single();
        reads.GetProperty("role").GetString().ShouldBe("dev");
        reads.GetProperty("parts").EnumerateArray().Select(p => p.GetString()).ShouldBe(["title"]);
        reads.GetProperty("parentParts").EnumerateArray().Select(p => p.GetString()).ShouldBe(["title"]);
        var working = Named(Named(doc.GetProperty("types"), "task").GetProperty("states"), "working");
        working.GetRawText().ShouldNotContain("\"reads\"");
        working.GetRawText().ShouldNotContain("\"claim\"");
    }

    // TC-C7
    [Fact]
    public void The_target_is_the_first_transition_and_do_lists_every_step()
    {
        var calls = new CommandCall[] { new("transition", new Dictionary<string, object?> { ["to"] = "x" }), new("transition", new Dictionary<string, object?> { ["to"] = "y" }) };
        var action = new ActionDefinition("go", "a", new EventMatch("submit", new Dictionary<string, object?> { ["trigger"] = "go" }), ["dev"], Do: calls, Type: "t");
        var stages = new Dictionary<string, IReadOnlyDictionary<string, StageContext>>
        {
            ["t"] = new Dictionary<string, StageContext> { ["a"] = new([], []), ["x"] = new([], []), ["y"] = new([], []) },
        };
        var def = new CombinedDefinition([action], new Dictionary<string, string> { ["t"] = "a" }, Substitute.For<ICommandRegistry>(), Reads: new DefinitionReads(stages, [], []));

        var json = JsonDocument.Parse(WorkflowExportJson.Serialize(WorkflowExport.Of(def, "hand", new ExportSource("hand.yaml", "")))).RootElement;

        var move = Move(json, "t", "a", "go");
        move.GetProperty("to").GetString().ShouldBe("x");
        move.GetProperty("do").EnumerateArray().Select(c => c.GetProperty("inputs").GetProperty("to").GetString()).ShouldBe(["x", "y"]);
    }

    [Fact]
    public void An_after_step_exports_the_trigger_it_fires()
    {
        var after = new CommandCall[] { new("merge", Fire: "merged"), new("prune") };
        var action = new ActionDefinition("go", "a", new EventMatch("submit", new Dictionary<string, object?> { ["trigger"] = "go" }), ["dev"], After: after, Type: "t");
        var stages = new Dictionary<string, IReadOnlyDictionary<string, StageContext>>
        {
            ["t"] = new Dictionary<string, StageContext> { ["a"] = new([], []) },
        };
        var def = new CombinedDefinition([action], new Dictionary<string, string> { ["t"] = "a" }, Substitute.For<ICommandRegistry>(), Reads: new DefinitionReads(stages, [], []));

        var text = WorkflowExportJson.Serialize(WorkflowExport.Of(def, "hand", new ExportSource("hand.yaml", "")));

        var json = JsonDocument.Parse(text).RootElement;
        Move(json, "t", "a", "go").GetProperty("after").GetRawText().ReplaceLineEndings("").Replace(" ", "")
            .ShouldBe("""[{"name":"merge","fire":"merged"},{"name":"prune"}]""");
        Valid(text).ShouldBeTrue();
    }

    // TC-C8
    [Fact]
    public void Empty_values_are_omitted_and_states_and_moves_arrays_stay()
    {
        var doc = Explain();

        var estimate = Named(doc.GetProperty("parts"), "estimate");
        var task = Named(doc.GetProperty("types"), "task");
        Named(doc.GetProperty("types"), "flag").TryGetProperty("create", out _).ShouldBeFalse();
        Named(doc.GetProperty("types"), "flag").TryGetProperty("partRefinements", out _).ShouldBeFalse();
        estimate.GetProperty("title").GetString().ShouldBe("Estimate");
        Named(task.GetProperty("states"), "done").GetProperty("moves").GetArrayLength().ShouldBe(0);
        Named(task.GetProperty("states"), "done").GetProperty("terminal").GetBoolean().ShouldBeTrue();
        var note = Move(doc, "task", "working", "note");
        note.GetProperty("do").EnumerateArray().Single().TryGetProperty("inputs", out _).ShouldBeFalse();
        note.TryGetProperty("before", out _).ShouldBeFalse();
        note.TryGetProperty("output", out _).ShouldBeFalse();
        Regex.IsMatch(doc.GetRawText(), "\"(title|description)\":\"\"").ShouldBeFalse();
    }

    [Fact]
    public void A_definition_without_an_id_is_named_by_the_fallback()
    {
        var dir = Directory.CreateTempSubdirectory("aw-export-id").FullName;
        try
        {
            var path = Path.Combine(dir, "my.workflow.yaml");
            File.WriteAllText(path, File.ReadAllText(Path.Combine(Root, "samples", "kanban.workflow.yaml")).Replace("id: Kanban\n", "").Replace("output: {schema: schemas/kanban-create.json}", ""));
            var def = Load(path);

            def.Id.ShouldBeNull();
            WorkflowExport.Of(def, "my", new ExportSource("my.workflow.yaml", "")).Workflow.Id.ShouldBe("my");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // TC-C11
    [Fact]
    public void The_text_is_lf_two_space_indented_with_one_trailing_newline_and_no_timestamp()
    {
        var text = Export(ExplainPath);

        text.ShouldNotContain("\r");
        text.ShouldNotStartWith("\uFEFF");
        text.ShouldEndWith("}\n");
        text.ShouldNotEndWith("\n\n");
        text.Split('\n').Where(l => l.Length > 0).ShouldAllBe(l => (l.Length - l.TrimStart(' ').Length) % 2 == 0);
        text.Split('\n')[1].ShouldStartWith("  \"format\"");
        Regex.IsMatch(text, @"\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}").ShouldBeFalse();
        text.ShouldNotContain(Root);
        text.ShouldNotContain(Root.Replace('\\', '/'));
    }

    // TC-C12
    [Fact]
    public void Html_significant_and_non_ASCII_characters_are_written_as_unicode_escapes_and_round_trip()
    {
        var text = Export(ExplainPath);

        text.ShouldContain("Title \\u003Cscript\\u003E\\u0026\\u0027");
        text.ShouldContain("Gr\\u00F6\\u00DFe");
        text.ShouldNotContain("<");
        text.ShouldNotContain("&");
        text.ShouldNotContain("'");
        text.Any(c => c > 127).ShouldBeFalse();
        JsonDocument.Parse(text).RootElement.GetProperty("parts")[0].GetProperty("title").GetString().ShouldBe("Title <script>&'");
    }

    private static readonly string DescribedPath = Path.Combine(Fixtures, "described.workflow.yaml");
    private static readonly string PlainEffectsPath = Path.Combine(Fixtures, "plain-effects.workflow.yaml");

    private static readonly JsonSchema Contract =
        JsonSchema.FromText(
            File.ReadAllText(Path.Combine(Root, "schemas", "agentworkflow-workflow-export.schema.json")), new BuildOptions { SchemaRegistry = new SchemaRegistry() });

    private static JsonElement Described() => JsonDocument.Parse(Export(DescribedPath)).RootElement;

    private static bool Has(JsonElement element) => element.TryGetProperty("description", out _);

    private static bool IsEffectMove(JsonElement element) => element.TryGetProperty("on", out var on) && on.GetString() == "effect";

    private static string? Text(JsonElement element) => element.TryGetProperty("description", out var text) ? text.GetString() : null;

    private static IEnumerable<JsonElement> Moves(JsonElement doc, string type) =>
        Named(doc.GetProperty("types"), type).GetProperty("states").EnumerateArray().SelectMany(s => s.GetProperty("moves").EnumerateArray());

    private static IEnumerable<JsonElement> Moves(JsonElement doc) => doc.GetProperty("types").EnumerateArray().SelectMany(t => Moves(doc, t.GetProperty("name").GetString()!));

    private static IEnumerable<JsonElement> Described(JsonElement doc) =>
        doc.GetProperty("types").EnumerateArray().SelectMany(t => new[] { t }.Concat(t.GetProperty("states").EnumerateArray())).Concat(Moves(doc));

    private static string? Of(CombinedDefinition def, string type, string? state = null, string? action = null) =>
        def.Descriptions.GetValueOrDefault(new DescriptionKey(type, state, action));

    private static bool Valid(string json) => Contract.Evaluate(JsonDocument.Parse(json).RootElement).IsValid;

    // TC5 (b part)
    [Fact]
    public void Combined_moves_of_two_types_with_the_same_name_each_carry_their_own_text()
    {
        var dir = Directory.CreateTempSubdirectory("aw-export-combined").FullName;
        try
        {
            var path = Path.Combine(dir, "two.workflow.yaml");
            File.WriteAllText(path, """
                roles: [dev]
                actions:
                  go: {if: {lease-claimed-by: true}, do: [lease-release]}
                types:
                  card:
                    initial: todo
                    states:
                      todo:
                        actions:
                          start: {description: Card start., uses: go, roles: dev, to: done}
                      done: {}
                  bug:
                    initial: todo
                    states:
                      todo:
                        actions:
                          start: {description: Bug start., uses: go, roles: dev, to: done}
                      done: {}
                """);

            var doc = JsonDocument.Parse(WorkflowExportJson.Serialize(WorkflowExport.Of(Load(path), "two", SourceOf(path)))).RootElement;

            Text(Move(doc, "card", "todo", "start")).ShouldBe("Card start.");
            Text(Move(doc, "bug", "todo", "start")).ShouldBe("Bug start.");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // TC6
    [Fact]
    public void Exported_text_equals_the_loaded_text_byte_for_byte()
    {
        var def = Load(DescribedPath);
        var doc = Described();

        Text(Named(doc.GetProperty("types"), "task")).ShouldBe(Of(def, "task"));
        Text(Named(Named(doc.GetProperty("types"), "task").GetProperty("states"), "doing")).ShouldBe("  A developer is working on it.  ");
        Text(Named(Named(doc.GetProperty("types"), "task").GetProperty("states"), "doing")).ShouldBe(Of(def, "task", "doing"));
        Text(Named(doc.GetProperty("types"), "story")).ShouldBe("A piece of user-facing work.");
        Text(Move(doc, "story", "open", "cancelled")).ShouldBe("A person stops the story and its open tasks.");
    }

    // TC7
    [Theory]
    [InlineData("plain-effects.golden.json", "plain-effects.workflow.yaml")]
    public void A_workflow_without_text_exports_without_a_description_key_and_byte_equal_to_its_golden(string golden, string workflow)
    {
        var path = Path.GetFullPath(Path.Combine(Fixtures, workflow));

        Load(path).Descriptions.ShouldBeEmpty();
        Export(path).ShouldBe(File.ReadAllText(Path.Combine(Fixtures, golden)).ReplaceLineEndings("\n"));
        Export(path).ShouldBe(Export(path));
        Export(path).ShouldNotContain("\"description\": \"The");
        // The engine's own sentence on its effect move is the one text a workflow without any carries.
        Described(JsonDocument.Parse(Export(path)).RootElement).Where(e => Has(e) && !IsEffectMove(e)).ShouldBeEmpty();
    }

    // TC8
    [Fact]
    public void A_workflow_with_effects_but_no_text_has_handlers_and_routes_and_no_description_key()
    {
        var doc = JsonDocument.Parse(Export(PlainEffectsPath)).RootElement;

        Moves(doc).Count(m => m.GetProperty("trigger").GetString() == "effect").ShouldBeGreaterThan(0);
        Moves(doc).Count(m => m.GetProperty("trigger").GetString() == "effect-fire").ShouldBeGreaterThan(0);
        Moves(doc).Where(Has).Select(m => m.GetProperty("trigger").GetString()).Distinct().ShouldBe(["effect"]);
    }

    // TC9
    [Fact]
    public void Simple_move_names_keep_their_format_in_the_export_model()
    {
        var def = Load(DescribedPath);

        def.Actions.Where(a => a.Name.StartsWith("task:go", StringComparison.Ordinal)).Select(a => a.Name).ShouldBe(["task:go:backlog->doing"]);
    }

    // TC16
    [Fact]
    public void A_simple_move_carries_its_text() => Text(Move(Described(), "task", "backlog", "go")).ShouldBe("Moves on with no guard.");

    // TC17
    [Fact]
    public void A_guarded_move_carries_its_text()
    {
        Text(Move(Described(), "task", "doing", "finish")).ShouldBe("The holder lets go of the task.");
        Move(Described(), "task", "doing", "finish").GetProperty("guards").GetArrayLength().ShouldBeGreaterThan(0);
    }

    // TC18
    [Fact]
    public void Role_variants_of_one_entry_share_its_text()
    {
        var claims = Moves(Described(), "task").Where(m => m.GetProperty("trigger").GetString() == "claim").ToList();

        claims.Select(m => string.Join(",", m.GetProperty("roles").EnumerateArray().Select(r => r.GetString()))).Order().ShouldBe(["dev", "senior"]);
        claims.Select(Text).ShouldBe(["A developer takes the task.", "A developer takes the task."]);
    }

    // TC19
    [Fact]
    public void An_event_move_carries_its_text() =>
        Moves(Described(), "task").Where(m => Text(m)?.StartsWith("The lease ran out", StringComparison.Ordinal) == true).Select(m => m.GetProperty("on").GetString())
            .ShouldBe(["lease-expired"]);

    // TC20
    [Fact]
    public void Every_event_of_a_multi_event_entry_shares_its_text()
    {
        var moves = Named(Named(Described().GetProperty("types"), "task").GetProperty("states"), "doing").GetProperty("moves").EnumerateArray()
            .Where(m => Text(m) == "A child settled or the lease ran out.").ToList();

        moves.Select(m => m.GetProperty("on").GetString()).ShouldBe(["child-settled", "lease-expired"]);
    }

    // TC21
    [Fact]
    public void An_effect_fire_route_carries_the_text_of_the_move_it_fires_and_none_when_that_has_none()
    {
        var routes = Moves(Described(), "task").Where(m => m.GetProperty("trigger").GetString() == "effect-fire").ToList();

        routes.Count.ShouldBe(2);
        routes.Select(Text).ShouldBe(["The story no longer needs this task.", "The story no longer needs this task."]);
        Moves(JsonDocument.Parse(Export(PlainEffectsPath)).RootElement, "task")
            .Where(m => m.GetProperty("trigger").GetString() == "effect-fire").All(m => !Has(m)).ShouldBeTrue();
    }

    // TC22, FX-4
    [Fact]
    public void An_effect_handler_carries_the_engine_sentence()
    {
        var doc = Described();
        var handlers = Moves(doc).Where(m => m.TryGetProperty("on", out var on) && on.GetString() == "effect").ToList();

        handlers.Count.ShouldBe(doc.GetProperty("types").EnumerateArray().Sum(t => t.GetProperty("states").GetArrayLength()));
        handlers.Select(Text).Distinct().ShouldBe(["Applies the changes that another move's effect makes to this item."]);
    }

    // TC23
    [Fact]
    public void Exports_with_and_without_text_are_format_version_2_and_fit_the_contract_schema()
    {
        var doc = Described();

        doc.GetProperty("formatVersion").GetInt32().ShouldBe(2);
        Valid(Export(DescribedPath)).ShouldBeTrue();
        Valid(Export(PlainEffectsPath)).ShouldBeTrue();
    }

    // F1
    [Fact]
    public void The_export_holds_the_v2_document_keys_after_types()
    {
        var path = Path.Combine(Root, "samples", "kanban.workflow.yaml");
        var text = File.ReadAllText(path).ReplaceLineEndings("\n");

        var doc = JsonDocument.Parse(Export(path)).RootElement;

        doc.EnumerateObject().Select(p => p.Name).ShouldBe(
            ["format", "formatVersion", "workflow", "roles", "parts", "types", "sourceFile", "source", "glossary", "topTypes", "creators"]);
        doc.GetProperty("formatVersion").GetInt32().ShouldBe(2);
        doc.GetProperty("sourceFile").GetString().ShouldBe("kanban.workflow.yaml");
        doc.GetProperty("source").GetString().ShouldBe(text);
        doc.GetProperty("glossary").EnumerateArray().Select(t => (t.GetProperty("term").GetString()!, t.GetProperty("text").GetString()!))
            .ShouldBe(WorkflowGlossary.Terms.Select(t => (t.Term, t.Text)));
        doc.GetProperty("topTypes").EnumerateArray().Select(t => t.GetString()).ShouldBe(["card"]);
        var creators = doc.GetProperty("creators").EnumerateArray().Single();
        creators.GetProperty("type").GetString().ShouldBe("card");
        creators.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ShouldBe(["human", "agent"]);
    }

    // F4
    [Fact]
    public void The_schema_rejects_version_1_and_each_missing_v2_key_and_a_path_in_the_file_name()
    {
        var text = Export(Path.Combine(Root, "samples", "kanban.workflow.yaml"));
        var node = System.Text.Json.Nodes.JsonNode.Parse(text)!.AsObject();

        Valid(text).ShouldBeTrue();
        string With(Action<System.Text.Json.Nodes.JsonObject> edit)
        {
            var copy = System.Text.Json.Nodes.JsonNode.Parse(text)!.AsObject();
            edit(copy);
            return copy.ToJsonString();
        }

        Valid(With(d => d["formatVersion"] = 1)).ShouldBeFalse();
        foreach (var key in new[] { "sourceFile", "source", "glossary", "topTypes", "creators" })
        {
            Valid(With(d => d.Remove(key))).ShouldBeFalse(key);
        }

        foreach (var name in new[] { "a/b.yaml", "a\\b.yaml", "..", "." })
        {
            Valid(With(d => d["sourceFile"] = name)).ShouldBeFalse(name);
        }

        node.ContainsKey("source").ShouldBeTrue();
    }

    // F19
    [Fact]
    public void A_workflow_with_no_create_offer_exports_empty_top_types_and_creators()
    {
        var path = Path.Combine(Fixtures, "plain-effects.workflow.yaml");
        var doc = Document(path);

        doc.Types.ShouldAllBe(t => t.Create == null);
        doc.TopTypes.ShouldBeEmpty();
        doc.Creators.ShouldBeEmpty();
    }

    private static JsonElement Exported(string yaml)
    {
        var dir = Directory.CreateTempSubdirectory("aw-export-facts").FullName;
        try
        {
            var path = Path.Combine(dir, "facts.workflow.yaml");
            File.WriteAllText(path, yaml);
            var text = Export(path);
            Valid(text).ShouldBeTrue();
            return JsonDocument.Parse(text).RootElement.Clone();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // FX-1
    [Fact]
    public void Derived_rules_are_exported_in_order_with_expanded_states()
    {
        var doc = Exported("""
            roles: [dev]
            types:
              flag:
                initial: open
                states:
                  open: {actions: {close: {roles: dev, to: closed}}}
                  closed: {}
              story:
                initial: merging
                derived:
                  - {name: blocked, when: [{children: flag, any-in: open, min: 1}]}
                  - {name: merging, state: merging, when: [{lease: held}]}
                  - {name: landed, when: [{activity: merge, outcome: clean}]}
                  - {name: stuck, when: [{activity: merge, unresolved: true}, {children: flag, none-in: {class: terminal}}]}
                  - {name: parked, state: done}
                states:
                  merging: {actions: {finish: {roles: dev, to: done}}}
                  done: {}
            """);

        Named(doc.GetProperty("types"), "story").GetProperty("derived").EnumerateArray().Select(r => JsonSerializer.Serialize(r)).ShouldBe(
        [
            """{"name":"blocked","when":[{"children":["flag"],"any-in":["open"],"min":1}]}""",
            """{"name":"merging","state":"merging","when":[{"lease":"held"}]}""",
            """{"name":"landed","when":[{"activity":"merge","outcome":"clean"}]}""",
            """{"name":"stuck","when":[{"activity":"merge","unresolved":true},{"children":["flag"],"none-in":["closed"],"min":0}]}""",
            """{"name":"parked","state":"done","when":[]}""",
        ]);
        Named(doc.GetProperty("types"), "flag").TryGetProperty("derived", out _).ShouldBeFalse();
    }

    private static string? Value(JsonElement move, string key) => move.TryGetProperty(key, out var value) ? value.GetString() : null;

    // AC9: a fired route says which trigger it fires; no other move does.
    [Fact]
    public void Only_an_effect_fire_route_names_the_fired_trigger()
    {
        var doc = JsonDocument.Parse(Export(Path.Combine(Root, "samples", "features", "15-effects.workflow.yaml"))).RootElement;

        var route = Named(Named(doc.GetProperty("types"), "task").GetProperty("states"), "backlog").GetProperty("moves").EnumerateArray()
            .Single(m => Value(m, "on") == "effect-fire" && Value(m, "fires") == "obsoleted");
        route.GetProperty("trigger").GetString().ShouldBe("effect-fire");
        Moves(doc).Where(m => Value(m, "on") != "effect-fire").Select(m => Value(m, "fires")).Distinct().ShouldBe([null]);
        Moves(doc).Any(m => Value(m, "on") == "effect").ShouldBeTrue();
        Moves(doc).Where(m => Value(m, "on") == "effect-fire").Any(m => Value(m, "fires") is null).ShouldBeFalse();
    }

    // AC23-AC25: a move entered by an event says under which action key it is written.
    [Fact]
    public void A_move_entered_by_an_event_names_its_action_key()
    {
        var doc = Exported("""
            roles: [dev]
            types:
              task:
                initial: doing
                states:
                  doing:
                    actions:
                      expire: {roles: system, on: lease-expired, to: done}
                      tasks-complete: {roles: system, on: child-settled, to: done}
                      sweep: {roles: system, on: [child-settled, lease-expired], to: done}
                      finish: {roles: dev, to: done}
                  done: {}
            """);

        Moves(doc).Select(m => (m.GetProperty("trigger").GetString(), Value(m, "key"))).ShouldBe(
        [
            ("lease-expired", "expire"), ("child-settled", "tasks-complete"), ("child-settled", "sweep"), ("lease-expired", "sweep"), ("finish", null),
        ]);
    }

    // AC23-AC25: fired routes and effect handlers are not entered by a written `on:`.
    [Fact]
    public void Effect_moves_name_no_action_key()
    {
        var doc = JsonDocument.Parse(Export(Path.Combine(Root, "samples", "features", "15-effects.workflow.yaml"))).RootElement;

        Moves(doc).Where(m => Value(m, "on") is "effect" or "effect-fire").Select(m => Value(m, "key")).Distinct().ShouldBe([null]);
    }

    // Blank text is reported under the key it was written under. Called directly: `description` and `display` share this reader.
    [Theory]
    [InlineData("description")]
    [InlineData("display")]
    public void Blank_text_is_reported_with_its_key(string key)
    {
        var map = new YMap(new Dictionary<string, YNode> { [key] = new YScalar("  ", Plain: false) });

        Should.Throw<YamlLoadException>(() => YamlReads.OptText(map, key, "types.spike")).Message.ShouldBe($"types.spike.{key}: {key} is blank");
    }

    // TC24
    [Fact]
    public void Text_is_present_exactly_where_it_was_written()
    {
        var doc = Described();
        var states = Named(doc.GetProperty("types"), "task").GetProperty("states").EnumerateArray().ToList();

        Has(Named(Named(doc.GetProperty("types"), "task").GetProperty("states"), "done")).ShouldBeFalse();
        Has(Move(doc, "task", "doing", "plain")).ShouldBeFalse();
        states.Count(Has).ShouldBe(3);
        Described(doc).Where(Has).All(e => Text(e)!.Trim().Length > 0).ShouldBeTrue();
    }

    // TC25
    [Fact]
    public void Description_is_the_last_key_of_each_object_that_has_it()
    {
        foreach (var e in Described(Described()).Where(Has))
            e.EnumerateObject().Last().Name.ShouldBe("description");
    }

    // TC26
    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    public void The_contract_schema_refuses_a_blank_description(string blank)
    {
        var text = Export(DescribedPath);
        var blanked = text.Replace("\"description\": \"A developer takes the task.\"", $"\"description\": {blank}");

        blanked.ShouldNotBe(text);
        Valid(text).ShouldBeTrue();
        Valid(blanked).ShouldBeFalse();
    }

    // TC27
    [Fact]
    public void Quotes_backslashes_markup_controls_and_emoji_round_trip_through_the_export()
    {
        var text = Export(DescribedPath);
        var task = Named(JsonDocument.Parse(text).RootElement.GetProperty("types"), "task");

        Text(task).ShouldBe("One step of a story, with \"quotes\", a back\\slash, </script>, a tab\t, a newline\nand an emoji \U0001F600.");
        text.ShouldNotContain("</script>");
        text.Where(c => char.IsControl(c) && c != '\n').ShouldBeEmpty();
    }

    private static string Spikes(string taskDisplay) => $$"""
        roles: [dev]
        types:
          spike:
            display: Research (spike)
            initial: todo
            states:
              todo: {}
          task:
            {{taskDisplay}}
            initial: todo
            states:
              todo: {}
        """;

    private static string ExportOf(string yaml)
    {
        var dir = Directory.CreateTempSubdirectory("aw-export-display").FullName;
        try
        {
            var path = Path.Combine(dir, "spikes.workflow.yaml");
            File.WriteAllText(path, yaml);
            return WorkflowExportJson.Serialize(WorkflowExport.Of(Load(path), "spikes", new ExportSource("spikes.workflow.yaml", "")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Every_type_carries_its_display_name_or_else_its_name()
    {
        var text = ExportOf(Spikes(""));

        var doc = JsonDocument.Parse(text).RootElement;
        doc.GetProperty("formatVersion").GetInt32().ShouldBe(2);
        doc.GetProperty("types").EnumerateArray().Select(t => (t.GetProperty("name").GetString(), t.GetProperty("display").GetString()))
            .ShouldBe([("spike", "Research (spike)"), ("task", "task")]);
        Valid(text).ShouldBeTrue();
    }

    [Fact]
    public void A_display_name_equal_to_the_type_name_exports_the_same_document_as_none() =>
        ExportOf(Spikes("display: task")).ShouldBe(ExportOf(Spikes("")));

    [Theory]
    [InlineData("\"Research (spike)\"", true)]
    [InlineData("3", false)]
    public void The_workflow_schema_accepts_a_text_display_name_only(string display, bool accepted)
    {
        var schema = JsonSchema.FromText(
            File.ReadAllText(Path.Combine(Root, "schemas", "agentworkflow-workflow.schema.json")), new BuildOptions { SchemaRegistry = new SchemaRegistry() });
        var workflow = """{"roles": ["dev"], "types": {"spike": {"display": DISPLAY, "initial": "todo", "states": {"todo": {}} } } }"""
            .Replace("DISPLAY", display);

        schema.Evaluate(JsonDocument.Parse(workflow).RootElement).IsValid.ShouldBe(accepted);
    }
}
