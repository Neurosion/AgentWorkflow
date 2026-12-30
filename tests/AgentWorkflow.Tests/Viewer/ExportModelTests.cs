using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Flows;
using Json.Schema;
using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// viewer/export-model.js run in Jint: parse, validate, state detail and choose of a workflow export.
public sealed class ExportModelTests
{
    private const string FormatMessage = "not a workflow export: format must be agentworkflow.workflow-export.";
    private const string Hostile = "<img src=x onerror=alert(1)>";

    private static readonly string Samples = Path.Combine(SourceTree.Root, "samples");
    private static readonly string Fixtures = Path.Combine(SourceTree.Root, "tests", "fixtures", "workflow-viewer");

    private static readonly JsonSchema Contract = JsonSchema.FromText(
        File.ReadAllText(Path.Combine(SourceTree.Root, "schemas", "agentworkflow-workflow-export.schema.json")),
        new BuildOptions { SchemaRegistry = new SchemaRegistry() });

    public static TheoryData<string> SampleNames() =>
        [.. Directory.GetFiles(Samples, "*.workflow.yaml").Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(Fixtures, name));

    private static JsonNode Node(string name) => JsonNode.Parse(Fixture(name))!;

    private static string SampleExport(string name) => WorkflowExportTests.Export(Path.Combine(Samples, name));

    private static bool Valid(JsonNode doc) => Contract.Evaluate(JsonDocument.Parse(doc.ToJsonString()).RootElement).IsValid;

    private static JsonNode Walk(JsonNode root, string path) =>
        path.Length == 0 ? root : path.Split('/').Aggregate(root, (n, seg) => int.TryParse(seg, out var i) ? n[i]! : n[seg]!);

    // "types/0/states/2" + "name" -> "types[0].states[2].name"
    private static string JsonPath(string path, string key) =>
        Regex.Replace(string.Join('.', path.Split('/', StringSplitOptions.RemoveEmptyEntries).Append(key)), @"\.(\d+)", "[$1]");

    private static JsHost Loaded(string text)
    {
        var host = new JsHost();
        host.Run($"globalThis.r = AwExport.parse({JsHost.Literal(text)}, 'x.json'); globalThis.w = r.workflow;");
        return host;
    }

    private static string Names(JsonElement array) => string.Join(",", array.EnumerateArray().Select(e => e.GetProperty("name").GetString()));

    // TC1
    [Theory]
    [MemberData(nameof(SampleNames))]
    public void Every_sample_export_parses_with_its_types_in_order(string sample)
    {
        var text = SampleExport(sample);
        var host = new JsHost();

        var result = host.Parse(text, sample);

        result.GetProperty("ok").GetBoolean().ShouldBeTrue();
        Names(result.GetProperty("workflow").GetProperty("types"))
            .ShouldBe(Names(JsonDocument.Parse(text).RootElement.GetProperty("types")));
    }

    // TC6
    [Fact]
    public void Kanban_doing_lists_finish_and_return_with_targets_and_roles()
    {
        var text = SampleExport("kanban.workflow.yaml");
        var host = Loaded(text);
        var raw = JsonDocument.Parse(text).RootElement.GetProperty("types")[0];
        var doing = raw.GetProperty("states").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "doing");

        var detail = host.Eval($"AwExport.stateDetail(w, {JsHost.Literal(raw.GetProperty("name").GetString()!)}, 'doing')");

        detail.GetProperty("initial").GetBoolean().ShouldBe(raw.GetProperty("initial").GetString() == "doing");
        detail.GetProperty("terminal").GetBoolean().ShouldBe(doing.GetProperty("terminal").GetBoolean());
        foreach (var (trigger, target) in new[] { ("finish", "done"), ("return", "todo") })
        {
            var move = detail.GetProperty("moves").EnumerateArray().Single(m => m.GetProperty("trigger").GetString() == trigger);
            var rawMove = doing.GetProperty("moves").EnumerateArray().Single(m => m.GetProperty("trigger").GetString() == trigger);
            move.GetProperty("to").GetString().ShouldBe(target);
            move.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ShouldBe(rawMove.GetProperty("roles").EnumerateArray().Select(r => r.GetString()));
        }
    }

    // TC7
    [Fact]
    public void Explanation_text_reaches_the_state_detail()
    {
        var host = Loaded(Fixture("explained.json"));

        var detail = host.Eval("AwExport.stateDetail(w, 'card', 'doing')");

        detail.GetProperty("description").GetString().ShouldBe("Someone is working on it.");
        var move = detail.GetProperty("moves")[0];
        move.GetProperty("description").GetString().ShouldBe("The work is finished.");
        move.GetProperty("fields").GetRawText().ShouldBe("""[{"name":"note","title":"Note field","description":"What happened.","required":false}]""");
        move.GetProperty("writes").GetRawText().ShouldBe("""[{"part":"note","title":"Note","description":"Free text for review."}]""");
        host.Eval("w.types[0].description").GetString().ShouldBe("A unit of work.");
    }

    // TC7 (allOf)
    [Fact]
    public void Field_text_is_read_from_allOf_members_with_the_top_level_value_first()
    {
        var host = Loaded(Fixture("explained-allof.json"));

        var fields = host.Eval("AwExport.stateDetail(w, 'card', 'doing').moves[0].fields");

        fields.GetRawText().ShouldBe(
            """
            [{"name":"nested","title":"Nested title","description":"Nested description.","required":false},{"name":"topwins","title":"Top title","description":"Nested wins here.","required":false},{"name":"firstwins","title":"First title","description":"Second description.","required":false}]
            """.Trim());
    }

    // TC8
    [Fact]
    public void Text_that_was_not_written_stays_absent()
    {
        var doc = Node("explained.json");
        Strip(doc);
        var host = Loaded(doc.ToJsonString());

        var detail = host.Eval("AwExport.stateDetail(w, 'card', 'doing')");

        detail.TryGetProperty("description", out _).ShouldBeFalse();
        var move = detail.GetProperty("moves")[0];
        move.TryGetProperty("description", out _).ShouldBeFalse();
        move.GetProperty("fields").GetRawText().ShouldBe("""[{"name":"note","required":false}]""");
        move.GetProperty("writes").GetRawText().ShouldBe("""[{"part":"note"}]""");
        host.Eval("'description' in w.types[0]").GetBoolean().ShouldBeFalse();
    }

    private static void Strip(JsonNode node)
    {
        switch (node)
        {
            case JsonObject o:
                o.Remove("title");
                o.Remove("description");
                foreach (var child in o.Select(p => p.Value).OfType<JsonNode>().ToList()) Strip(child);
                break;
            case JsonArray a:
                foreach (var child in a.OfType<JsonNode>()) Strip(child);
                break;
        }
    }

    // TC9
    [Fact]
    public void Move_details_carry_target_event_lease_steps_and_filed_types()
    {
        var host = Loaded(Fixture("moves.json"));
        var moves = host.Eval("AwExport.stateDetail(w, 't', 's').moves").EnumerateArray().ToDictionary(m => m.GetProperty("trigger").GetString()!);

        moves["stay"].TryGetProperty("to", out _).ShouldBeFalse();
        moves["back"].GetProperty("returns").GetBoolean().ShouldBeTrue();
        moves["child-done"].GetProperty("on").GetString().ShouldBe("child-done");
        moves["take"].GetProperty("lease").GetString().ShouldBe("7200s");
        moves["stay"].TryGetProperty("lease", out _).ShouldBeFalse();
        moves["steps"].GetProperty("steps").GetRawText().ShouldBe("""{"guards":["g1"],"before":["b1","b2"],"do":["transition"],"after":["a1"]}""");
        moves["file"].GetProperty("files").GetRawText().ShouldBe("""["task"]""");
        moves.Where(m => m.Key != "back").Select(m => m.Value.GetProperty("returns").GetBoolean()).ShouldAllBe(r => !r);
        moves.Where(m => m.Key != "file").Select(m => m.Value.GetProperty("files").GetArrayLength()).ShouldAllBe(n => n == 0);
    }

    // AC9: the viewer words a fired move from the trigger it fires.
    [Fact]
    public void The_fired_trigger_is_kept_where_the_export_names_it()
    {
        var doc = Node("moves.json");
        doc["types"]![0]!["states"]![0]!["moves"]![0]!["fires"] = "obsoleted";
        var host = Loaded(doc.ToJsonString());

        var moves = host.Eval("w.types[0].states[0].moves.map(m => 'fires' in m ? m.fires : null)").EnumerateArray().ToList();

        moves[0].GetString().ShouldBe("obsoleted");
        moves.Skip(1).ShouldNotBeEmpty();
        moves.Skip(1).ShouldAllBe(m => m.ValueKind == JsonValueKind.Null);
    }

    // AC23-AC25: the source view finds an event move's lines by its action key.
    [Fact]
    public void The_action_key_is_kept_where_the_export_names_it()
    {
        var doc = Node("moves.json");
        doc["types"]![0]!["states"]![0]!["moves"]![0]!["key"] = "expire";
        var host = Loaded(doc.ToJsonString());

        var moves = host.Eval("w.types[0].states[0].moves.map(m => 'key' in m ? m.key : null)").EnumerateArray().ToList();

        moves[0].GetString().ShouldBe("expire");
        moves.Skip(1).ShouldNotBeEmpty();
        moves.Skip(1).ShouldAllBe(m => m.ValueKind == JsonValueKind.Null);
    }

    // TC10
    [Fact]
    public void Unknown_keys_are_ignored()
    {
        var plain = Node("explained.json");
        var noisy = Node("explained.json");
        plain["glossary"] = new JsonArray(new JsonObject { ["term"] = "T", ["text"] = "x" });
        plain["creators"] = new JsonArray(new JsonObject { ["type"] = plain["types"]![0]!["name"]!.GetValue<string>(), ["roles"] = new JsonArray("r") });
        noisy["glossary"] = JsonNode.Parse(plain["glossary"]!.ToJsonString());
        noisy["creators"] = JsonNode.Parse(plain["creators"]!.ToJsonString());
        noisy["glossary"]![0]!["extra"] = 1;
        noisy["creators"]![0]!["extra"] = 1;
        noisy["extra"] = 1;
        noisy["parts"]![0]!["extra"] = "p";
        noisy["types"]![0]!["extra"] = new JsonObject { ["a"] = 1 };
        noisy["types"]![0]!["states"]![0]!["extra"] = true;
        noisy["types"]![0]!["states"]![0]!["moves"]![0]!["extra"] = new JsonArray(1, 2);
        var host = new JsHost();

        var left = host.Parse(plain.ToJsonString());
        var right = host.Parse(noisy.ToJsonString());

        right.GetProperty("ok").GetBoolean().ShouldBeTrue();
        right.GetProperty("workflow").GetRawText().ShouldBe(left.GetProperty("workflow").GetRawText());
    }

    // TC11
    [Theory]
    [InlineData("nope", "doing")]
    [InlineData("card", "nope")]
    [InlineData("__proto__", "todo")]
    [InlineData("card", "constructor")]
    public void State_detail_of_an_absent_target_is_null(string type, string state)
    {
        var host = Loaded(SampleExport("kanban.workflow.yaml"));

        host.Eval($"AwExport.stateDetail(w, {JsHost.Literal(type)}, {JsHost.Literal(state)})").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    // TC12
    [Theory]
    [InlineData("{\"format\":")]
    [InlineData("")]
    public void Text_that_is_not_JSON_is_refused(string text)
    {
        var result = new JsHost().Parse(text, "bad.json");

        result.GetProperty("ok").GetBoolean().ShouldBeFalse();
        result.GetProperty("error").GetProperty("source").GetString().ShouldBe("bad.json");
        result.GetProperty("error").GetProperty("problem").GetString()!.ShouldMatch(@"^not JSON: .+\.$");
        result.TryGetProperty("workflow", out _).ShouldBeFalse();
    }

    // TC13
    [Theory]
    [InlineData("format-missing", FormatMessage)]
    [InlineData("format-other", FormatMessage)]
    [InlineData("version-1", "export format version 1 is not supported (this viewer reads 2). Export the workflow again with aw export-workflow.")]
    [InlineData("version-0", "export format version 0 is not supported (this viewer reads 2). Export the workflow again with aw export-workflow.")]
    [InlineData("version-minus", "export format version -1 is not supported (this viewer reads 2). Export the workflow again with aw export-workflow.")]
    [InlineData("version-3", "export format version 3 is not supported (this viewer reads 2).")]
    [InlineData("version-missing", null)]
    [InlineData("version-string", null)]
    public void Wrong_format_or_version_is_refused_alone(string row, string? expected)
    {
        var doc = Node("minimal.json");
        switch (row)
        {
            case "format-missing": doc.AsObject().Remove("format"); break;
            case "format-other": doc["format"] = "other"; break;
            case "version-1": doc["formatVersion"] = 1; break;
            case "version-0": doc["formatVersion"] = 0; break;
            case "version-minus": doc["formatVersion"] = -1; break;
            case "version-3": doc["formatVersion"] = 3; break;
            case "version-missing": doc.AsObject().Remove("formatVersion"); break;
            default: doc["formatVersion"] = "2"; break;
        }
        // A second fault must not appear: format and version stop the check.
        doc.AsObject().Remove("types");

        var result = new JsHost().Parse(doc.ToJsonString());

        result.GetProperty("ok").GetBoolean().ShouldBeFalse();
        result.TryGetProperty("workflow", out _).ShouldBeFalse();
        var problem = result.GetProperty("error").GetProperty("problem").GetString()!;
        problem.ShouldNotBeEmpty();
        problem.ShouldNotContain("more problem");
        if (expected is not null) problem.ShouldBe(expected);
    }

    // TC14
    [Theory]
    [InlineData("", "workflow", "\"x\"")]
    [InlineData("workflow", "id", "5")]
    [InlineData("", "roles", "\"x\"")]
    [InlineData("", "parts", "\"x\"")]
    [InlineData("", "types", "\"x\"")]
    [InlineData("parts/0", "name", "5")]
    [InlineData("types/0", "name", "5")]
    [InlineData("types/0", "initial", "5")]
    [InlineData("types/0", "states", "\"x\"")]
    [InlineData("types/0/states/2", "name", "5")]
    [InlineData("types/0/states/2", "terminal", "\"x\"")]
    [InlineData("types/0/states/2", "moves", "\"x\"")]
    [InlineData("types/0/states/1/moves/0", "trigger", "5")]
    [InlineData("types/0/states/1/moves/0", "roles", "\"x\"")]
    public void A_broken_shape_gives_one_problem_at_the_key_and_fails_the_contract(string path, string key, string wrong)
    {
        foreach (var removed in new[] { true, false })
        {
            var doc = Node("minimal.json");
            var parent = Walk(doc, path).AsObject();
            if (removed) parent.Remove(key);
            else parent[key] = JsonNode.Parse(wrong);

            var problems = ValidateProblems(doc);

            Valid(doc).ShouldBeFalse();
            problems.Count.ShouldBe(1, string.Join(" | ", problems));
            problems[0].ShouldStartWith(JsonPath(path, key) + ": ");
            if (!removed && key == "roles" && path.EndsWith("moves/0"))
            {
                problems[0].ShouldBe("types[0].states[1].moves[0].roles: expected a list of names.");
            }
        }
    }

    private static List<string> ValidateProblems(JsonNode doc)
    {
        var host = new JsHost();
        return [.. host.Eval($"AwExport.validate(JSON.parse({JsHost.Literal(doc.ToJsonString())}))").EnumerateArray().Select(e => e.GetString()!)];
    }

    // TC15
    [Theory]
    [InlineData("types/0", "initial", "types[0].initial: state dne is not in type card.")]
    [InlineData("types/0/states/0/moves/0", "to", "types[0].states[0].moves[0].to: state dne is not in type card.")]
    public void A_state_reference_to_nothing_is_refused_though_the_contract_allows_it(string path, string key, string expected)
    {
        var doc = Node("minimal.json");
        Walk(doc, path)[key] = "dne";

        ValidateProblems(doc).ShouldBe([expected]);
        Valid(doc).ShouldBeTrue();
    }

    // TC16
    [Fact]
    public void The_first_problem_is_shown_with_a_count_of_the_rest_in_document_order()
    {
        const string first = "types[0].states[1].moves[0].roles: expected a list of names.";
        var text = Fixture("three-problems.json");
        var host = new JsHost();

        ValidateProblems(JsonNode.Parse(text)!).ShouldBe(
        [
            first,
            "types[0].states[1].moves[1].roles: expected a list of names.",
            "types[1].states[0].moves[0].roles: expected a list of names.",
        ]);
        host.Parse(text, "x.json").GetProperty("error").GetProperty("problem").GetString().ShouldBe(first + " (2 more problems)");

        var two = JsonNode.Parse(text)!;
        two["types"]![1]!["states"]![0]!["moves"]![0]!["roles"] = new JsonArray("x");
        host.Parse(two.ToJsonString()).GetProperty("error").GetProperty("problem").GetString().ShouldBe(first + " (1 more problem)");

        var one = JsonNode.Parse(two.ToJsonString())!;
        one["types"]![0]!["states"]![1]!["moves"]![1]!["roles"] = new JsonArray("x");
        host.Parse(one.ToJsonString()).GetProperty("error").GetProperty("problem").GetString().ShouldBe(first);
    }

    // TC17
    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("\"text\"")]
    [InlineData("{}")]
    public void Documents_that_are_not_objects_or_are_empty_fail_as_not_an_export(string text)
    {
        var result = new JsHost().Parse(text);

        result.GetProperty("ok").GetBoolean().ShouldBeFalse();
        result.TryGetProperty("workflow", out _).ShouldBeFalse();
        result.GetProperty("error").GetProperty("problem").GetString().ShouldBe(FormatMessage);
    }

    // TC17
    [Fact]
    public void No_types_and_no_states_are_refused_with_their_own_problems()
    {
        var noTypes = Node("minimal.json");
        noTypes["types"] = new JsonArray();
        var noStates = Node("minimal.json");
        noStates["types"]![0]!["states"] = new JsonArray();
        var host = new JsHost();

        var left = host.Parse(noTypes.ToJsonString());
        var right = host.Parse(noStates.ToJsonString());

        left.GetProperty("ok").GetBoolean().ShouldBeFalse();
        left.GetProperty("error").GetProperty("problem").GetString().ShouldBe("types: no item types to show.");
        Valid(noTypes).ShouldBeTrue();
        right.GetProperty("ok").GetBoolean().ShouldBeFalse();
        right.GetProperty("error").GetProperty("problem").GetString().ShouldBe("types[0].initial: state a is not in type card.");
        right.TryGetProperty("workflow", out _).ShouldBeFalse();
    }

    // TC18
    [Fact]
    public void Hostile_text_comes_back_unchanged_and_special_names_work()
    {
        var host = new JsHost();
        var before = host.Eval("Object.getOwnPropertyNames(Object.prototype).join()").GetString();
        host.Run($"globalThis.r = AwExport.parse({JsHost.Literal(Fixture("hostile.json"))}, 'h.json'); globalThis.w = r.workflow;");

        host.Eval("r.ok").GetBoolean().ShouldBeTrue();
        host.Eval("w.id").GetString().ShouldBe(Hostile);
        host.Eval("w.roles[0]").GetString().ShouldBe(Hostile);
        host.Eval("w.parts[0]").GetRawText().ShouldBe($$"""{"name":"{{Hostile}}","title":"{{Hostile}}","description":"{{Hostile}}"}""");
        host.Eval("w.types[0].name").GetString().ShouldBe("constructor");
        host.Eval("w.types[0].description").GetString().ShouldBe(Hostile);
        host.Eval("w.sourceFile").GetString().ShouldBe(Hostile + ".yaml");
        host.Eval("w.source").GetString().ShouldBe($"id: <script>alert(1)</script>\n{{{{x}}}}\n</script>");
        host.Eval("w.glossary[0]").GetRawText().ShouldBe($$"""{"term":"__proto__","text":"{{Hostile}}"}""");

        var detail = host.Eval("AwExport.stateDetail(w, 'constructor', w.types[0].initial)");
        detail.GetProperty("name").GetString().ShouldBe(Hostile);
        detail.GetProperty("description").GetString().ShouldBe(Hostile);
        var move = detail.GetProperty("moves")[0];
        move.GetProperty("trigger").GetString().ShouldBe(Hostile);
        move.GetProperty("description").GetString().ShouldBe(Hostile);
        move.GetProperty("roles")[0].GetString().ShouldBe(Hostile);
        move.GetProperty("fields").GetRawText().ShouldBe($$"""[{"name":"{{Hostile}}","title":"{{Hostile}}","description":"{{Hostile}}","required":false}]""");
        move.GetProperty("writes").GetRawText().ShouldBe($$"""[{"part":"{{Hostile}}","title":"{{Hostile}}","description":"{{Hostile}}"}]""");
        host.Eval("w.types[0].states.map(s => s.name)").EnumerateArray().Select(n => n.GetString()).ShouldBe([Hostile, "__proto__"]);
        host.Eval("AwExport.stateDetail(w, 'constructor', '__proto__') !== null").GetBoolean().ShouldBeTrue();
        host.Eval("Object.getOwnPropertyNames(Object.prototype).join()").GetString().ShouldBe(before);
    }

    // An export with one type per entry of `counts`; each type holds that many states, the first is initial.
    private static string ExportWithStates(params int[] counts)
    {
        var types = counts.Select((count, t) => new JsonObject
        {
            ["name"] = t == 0 ? "card" : t == 1 ? "task" : $"type{t}",
            ["initial"] = "s0",
            ["states"] = new JsonArray([.. Enumerable.Range(0, count).Select(i => (JsonNode)new JsonObject
            {
                ["name"] = $"s{i}",
                ["terminal"] = false,
                ["moves"] = new JsonArray(),
            })]),
        });
        var doc = Node("minimal.json");
        doc["types"] = new JsonArray([.. types]);
        return doc.ToJsonString();
    }

    private static string CapMessage(int n) => $"too many states: {n} (this viewer shows at most 1000).";

    // TC58
    [Fact]
    public void Export_over_the_state_cap_is_refused_with_no_workflow()
    {
        var host = new JsHost();

        var result = host.Parse(ExportWithStates(600, 401), "kanban.json");

        result.GetProperty("ok").GetBoolean().ShouldBeFalse();
        result.GetProperty("error").GetProperty("source").GetString().ShouldBe("kanban.json");
        result.GetProperty("error").GetProperty("problem").GetString().ShouldBe(CapMessage(1001));
        result.TryGetProperty("workflow", out _).ShouldBeFalse();
    }

    // TC59
    [Fact]
    public void Export_at_the_state_cap_is_accepted_with_every_state()
    {
        var host = Loaded(ExportWithStates(600, 400));

        host.Eval("r.ok").GetBoolean().ShouldBeTrue();
        host.Eval("w.types[0].states.length").GetInt32().ShouldBe(600);
        host.Eval("w.types[1].states.length").GetInt32().ShouldBe(400);
        host.Eval("w.types.reduce((n, t) => n + t.states.length, 0)").GetInt32().ShouldBe(1000);
    }

    // TC60
    [Theory]
    [InlineData(1001, new[] { 1001 })]
    [InlineData(1001, new[] { 500, 499, 2 })]
    [InlineData(5000, new[] { 5000 })]
    public void State_cap_counts_across_all_types(int total, int[] counts)
    {
        var result = new JsHost().Parse(ExportWithStates(counts));

        result.GetProperty("ok").GetBoolean().ShouldBeFalse();
        result.GetProperty("error").GetProperty("problem").GetString().ShouldBe(CapMessage(total));
    }

    // TC60 (boundary)
    [Fact]
    public void Three_types_adding_up_to_the_cap_are_accepted()
    {
        new JsHost().Parse(ExportWithStates(500, 499, 1)).GetProperty("ok").GetBoolean().ShouldBeTrue();
    }

    // TC61
    [Fact]
    public void Shape_problem_wins_over_the_state_cap()
    {
        var doc = JsonNode.Parse(ExportWithStates(1001))!;
        doc["types"]![0]!["initial"] = "missing";

        var result = new JsHost().Parse(doc.ToJsonString());

        result.GetProperty("ok").GetBoolean().ShouldBeFalse();
        result.GetProperty("error").GetProperty("problem").GetString().ShouldBe("types[0].initial: state missing is not in type card.");
    }

    // TC62
    [Theory]
    [InlineData("missing")]
    [InlineData("string")]
    [InlineData("null")]
    [InlineData("true")]
    public void Non_numeric_format_version_gets_the_must_be_a_number_message(string row)
    {
        var doc = Node("minimal.json");
        switch (row)
        {
            case "missing": doc.AsObject().Remove("formatVersion"); break;
            case "string": doc["formatVersion"] = "2"; break;
            case "null": doc["formatVersion"] = null; break;
            default: doc["formatVersion"] = true; break;
        }

        var result = new JsHost().Parse(doc.ToJsonString());

        result.GetProperty("error").GetProperty("problem").GetString().ShouldBe("not a workflow export: formatVersion must be the number 2.");
    }

    private static JsHost ChooseHost()
    {
        var host = new JsHost();
        var doc = Node("minimal.json");
        doc["types"] = new JsonArray(
            Type("card", "todo", "todo", "doing"),
            Type("task", "open", "open"));
        host.Run($"globalThis.w = AwExport.parse({JsHost.Literal(doc.ToJsonString())}, 'x.json').workflow;");
        return host;

        static JsonNode Type(string name, string initial, params string[] states) => new JsonObject
        {
            ["name"] = name,
            ["initial"] = initial,
            ["states"] = new JsonArray([.. states.Select(s => (JsonNode)new JsonObject { ["name"] = s, ["terminal"] = false, ["moves"] = new JsonArray() })]),
        };
    }

    // TC63
    [Theory]
    [InlineData("'nope'", "'doing'", "card", "todo", "type nope not in this workflow. state doing not applied")]
    [InlineData("'nope'", "undefined", "card", "todo", "type nope not in this workflow")]
    [InlineData("'card'", "'zzz'", "card", "todo", "state zzz not in type card")]
    [InlineData("'task'", "undefined", "task", "open", "")]
    [InlineData("'card'", "'doing'", "card", "doing", "")]
    [InlineData("undefined", "'doing'", "card", "doing", "")]
    [InlineData("undefined", "'zzz'", "card", "todo", "state zzz not in type card")]
    [InlineData("''", "''", "card", "todo", "")]
    [InlineData("null", "null", "card", "todo", "")]
    [InlineData("'__proto__'", "'x'", "card", "todo", "type __proto__ not in this workflow. state x not applied")]
    [InlineData("'constructor'", "'x'", "card", "todo", "type constructor not in this workflow. state x not applied")]
    public void Choose_picks_type_and_state_and_words_the_notice(string wantType, string wantState, string type, string state, string notice)
    {
        var chosen = ChooseHost().Eval($"AwExport.choose(w, {wantType}, {wantState})");

        chosen.GetProperty("type").GetString().ShouldBe(type);
        chosen.GetProperty("state").GetString().ShouldBe(state);
        chosen.GetProperty("notice").GetString().ShouldBe(notice);
    }

    // F6
    [Fact]
    public void Normalize_exposes_the_five_v2_keys_as_own_copies()
    {
        var doc = Node("minimal.json");
        doc["glossary"] = new JsonArray(new JsonObject { ["term"] = "When", ["text"] = "Picks the move." });
        doc["topTypes"] = new JsonArray("card");
        doc["creators"] = new JsonArray(new JsonObject { ["type"] = "card", ["roles"] = new JsonArray("x") });

        var host = Loaded(doc.ToJsonString());

        host.Eval("w.sourceFile").GetString().ShouldBe("minimal.workflow.yaml");
        host.Eval("w.source").GetString().ShouldBe("id: minimal\n");
        host.Eval("w.glossary").GetRawText().ShouldBe("""[{"term":"When","text":"Picks the move."}]""");
        host.Eval("w.topTypes").GetRawText().ShouldBe("""["card"]""");
        host.Eval("w.creators").GetRawText().ShouldBe("""[{"type":"card","roles":["x"]}]""");
    }

    // F7
    [Fact]
    public void A_version_1_export_is_refused_with_the_export_again_message()
    {
        var doc = Node("minimal.json");
        doc["formatVersion"] = 1;

        var result = new JsHost().Parse(doc.ToJsonString(), "kanban.json");

        result.GetProperty("ok").GetBoolean().ShouldBeFalse();
        result.TryGetProperty("workflow", out _).ShouldBeFalse();
        result.GetProperty("error").GetProperty("source").GetString().ShouldBe("kanban.json");
        result.GetProperty("error").GetProperty("problem").GetString()
            .ShouldBe("export format version 1 is not supported (this viewer reads 2). Export the workflow again with aw export-workflow.");
    }

    // F8: 2.0 is the number 2 in JSON text.
    [Fact]
    public void Version_2_written_as_2_point_0_loads()
    {
        var text = Fixture("minimal.json").Replace("\"formatVersion\": 2", "\"formatVersion\": 2.0");

        text.ShouldContain("2.0");
        new JsHost().Parse(text).GetProperty("ok").GetBoolean().ShouldBeTrue();
    }

    // F9
    [Theory]
    [InlineData("sourceFile")]
    [InlineData("source")]
    [InlineData("glossary")]
    [InlineData("topTypes")]
    [InlineData("creators")]
    public void A_missing_v2_key_is_one_problem_naming_it(string key)
    {
        var doc = Node("minimal.json");
        doc.AsObject().Remove(key);

        var result = new JsHost().Parse(doc.ToJsonString(), "kanban.json");

        result.GetProperty("ok").GetBoolean().ShouldBeFalse();
        result.TryGetProperty("workflow", out _).ShouldBeFalse();
        result.GetProperty("error").GetProperty("problem").GetString().ShouldBe(key + ": is required.");
        ValidateProblems(doc).ShouldBe([key + ": is required."]);
        Valid(doc).ShouldBeFalse();
    }

    // F10
    [Theory]
    [InlineData("source", "5", "source: expected text.")]
    [InlineData("sourceFile", "\"\"", "sourceFile: expected a file name without a path.")]
    [InlineData("sourceFile", "\"a/b.yaml\"", "sourceFile: expected a file name without a path.")]
    [InlineData("sourceFile", "\"a\\\\b.yaml\"", "sourceFile: expected a file name without a path.")]
    [InlineData("sourceFile", "\"..\"", "sourceFile: expected a file name without a path.")]
    [InlineData("sourceFile", "\"../x.yaml\"", "sourceFile: expected a file name without a path.")]
    [InlineData("sourceFile", "\".\"", "sourceFile: expected a file name without a path.")]
    [InlineData("glossary", "{}", "glossary: expected a list.")]
    [InlineData("glossary", "[{\"term\": \"A\"}]", "glossary[0].text: is required.")]
    [InlineData("glossary", "[{\"term\": \"\", \"text\": \"t\"}]", "glossary[0].term: expected a non-empty string.")]
    [InlineData("topTypes", "[\"nope\"]", "topTypes[0]: type nope is not declared.")]
    [InlineData("creators", "[{\"type\": \"nope\", \"roles\": []}]", "creators[0].type: type nope is not declared.")]
    [InlineData("creators", "[{\"type\": \"card\", \"roles\": [5]}]", "creators[0].roles: expected a list of names.")]
    public void A_wrong_v2_shape_gives_one_problem_at_the_key(string key, string wrong, string expected)
    {
        var doc = Node("minimal.json");
        doc[key] = JsonNode.Parse(wrong);

        var result = new JsHost().Parse(doc.ToJsonString());

        result.GetProperty("ok").GetBoolean().ShouldBeFalse();
        result.GetProperty("error").GetProperty("problem").GetString().ShouldBe(expected);
    }

    // F19
    [Fact]
    public void An_export_with_no_top_types_loads()
    {
        var doc = Node("minimal.json");

        doc["topTypes"]!.AsArray().Count.ShouldBe(0);
        doc["creators"]!.AsArray().Count.ShouldBe(0);
        new JsHost().Parse(doc.ToJsonString()).GetProperty("ok").GetBoolean().ShouldBeTrue();
    }

    // F17: every export the repo ships or documents is version 2 and loads.
    [Fact]
    public void Every_shipped_export_file_and_doc_example_is_version_2_and_loads()
    {
        var skip = new[] { "/bin/", "/obj/", "/agents/", "/.git/", "/node_modules/", "/.scratch" };
        var json = Directory.EnumerateFiles(SourceTree.Root, "*.json", SearchOption.AllDirectories)
            .Select(f => "/" + Path.GetRelativePath(SourceTree.Root, f).Replace('\\', '/')).Where(f => !skip.Any(f.Contains)).Where(f => !f.EndsWith("/three-problems.json"))
            .Select(f => (Name: f, Text: File.ReadAllText(SourceTree.Root + f))).Where(f => f.Text.Contains("\"format\": \"agentworkflow.workflow-export\"")).ToList();
        var blocks = Directory.EnumerateFiles(Path.Combine(SourceTree.Root, "docs"), "*.md")
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"```json\r?\n(?<body>.*?)```", RegexOptions.Singleline)
                .Select(m => (Name: f.Replace('\\', '/'), Text: m.Groups["body"].Value)))
            .Where(b => b.Text.Contains("\"format\": \"agentworkflow.workflow-export\"")).ToList();

        json.Count.ShouldBeGreaterThan(5);
        blocks.ShouldNotBeEmpty();
        foreach (var (name, text) in json.Concat(blocks))
        {
            var result = new JsHost().Parse(text, name);
            result.GetProperty("ok").GetBoolean().ShouldBeTrue(name);
            JsonDocument.Parse(text).RootElement.GetProperty("formatVersion").GetInt32().ShouldBe(2, name);
        }
    }

    // TC64
    [Fact]
    public void Share_link_choice_goes_through_AwExport_choose()
    {
        var source = File.ReadAllText(Path.Combine(SourceTree.Root, "viewer", "viewer.js"));

        source.ShouldContain("AwExport.choose(");
        source.ShouldNotContain("function select(");
        source.ShouldContain("chosen.notice");
        source.ShouldNotContain("chosen.notes");
        new JsHost().Eval("Object.keys(AwExport)").EnumerateArray().Select(k => k.GetString()).Order(StringComparer.Ordinal)
            .ShouldBe(["choose", "parse", "stateDetail", "validate"]);
    }

    // Raw `guards`/`do` of one move as the export holds them: [{name, inputs?}].
    private static JsonNode RawCalls(JsonNode? calls) =>
        new JsonArray([.. (calls?.AsArray() ?? []).Select(c => (JsonNode)new JsonObject(c!.AsObject().Where(p => p.Key is "name" or "inputs").Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))))]);

    // Same JSON value, ignoring text escapes and spacing.
    private static bool Same(JsonElement actual, JsonNode expected) => JsonNode.DeepEquals(JsonNode.Parse(actual.GetRawText()), expected);

    private static IEnumerable<(string Path, JsonNode Move)> RawMoves(JsonNode doc) =>
        doc["types"]!.AsArray().SelectMany((t, ti) => t!["states"]!.AsArray().SelectMany((st, si) =>
            st!["moves"]!.AsArray().Select((m, mi) => ($"types/{ti}/states/{si}/moves/{mi}", m!))));

    // extra: guard and do inputs and claim reads reach every normalized move as plain data
    [Fact]
    public void Calls_inputs_and_claim_reads_of_every_dogfood_move_reach_the_normalized_move()
    {
        var text = SampleExport("agentworkflow.dogfood.workflow.yaml");
        var doc = JsonNode.Parse(text)!;
        var host = Loaded(text);

        foreach (var (path, raw) in RawMoves(doc))
        {
            var parts = path.Split('/');
            var normalized = $"w.types[{parts[1]}].states[{parts[3]}].moves[{parts[5]}]";
            Same(host.Eval($"{normalized}.calls.guards"), RawCalls(raw["guards"])).ShouldBeTrue(path);
            Same(host.Eval($"{normalized}.calls.do"), RawCalls(raw["do"])).ShouldBeTrue(path);
            JsonNode reads = new JsonArray([.. (raw["claim"]?["reads"]?.AsArray() ?? []).Select(r => (JsonNode)new JsonObject
            {
                ["role"] = r!["role"]!.DeepClone(),
                ["parts"] = r["parts"]?.DeepClone() ?? new JsonArray(),
                ["parentParts"] = r["parentParts"]?.DeepClone() ?? new JsonArray(),
            })]);
            Same(host.Eval($"{normalized}.reads"), reads).ShouldBeTrue(path);
        }

        host.Eval("w.types.flatMap(t => t.states).flatMap(s => s.moves).filter(m => m.calls.do.some(c => c.name === 'emit-effect' && c.inputs && typeof c.inputs === 'object')).length").GetInt32().ShouldBeGreaterThan(0);
        host.Eval("w.types.flatMap(t => t.states).flatMap(s => s.moves).filter(m => m.calls.guards.some(c => c.name === 'children-all-in' && c.inputs && typeof c.inputs === 'object')).length").GetInt32().ShouldBeGreaterThan(0);
        host.Eval("w.types.flatMap(t => t.states).flatMap(s => s.moves).filter(m => m.reads.some(r => r.parts.length > 0)).length").GetInt32().ShouldBeGreaterThan(0);
    }

    // extra: required flags and bind pairs
    [Fact]
    public void Fields_say_whether_they_are_required_and_bindings_pair_each_property_with_its_part()
    {
        var host = Loaded(Fixture("detail-chips.json"));

        host.Eval("w.types[0].states[0].moves[1].fields.map(f => [f.name, f.required])").GetRawText().ShouldBe("""[["text",true],["extra",false]]""");
        host.Eval("w.types[0].states[0].moves[1].bindings").GetRawText().ShouldBe("""[{"property":"text","part":"description"},{"property":"extra","part":"notes"}]""");
        host.Eval("w.types[0].states[0].moves[1].binds").GetRawText().ShouldBe("""["description","notes"]""");
        host.Eval("w.types[0].states[0].moves[0].bindings.length").GetInt32().ShouldBe(0);
        host.Eval("AwExport.stateDetail(w, 'card', 'a').moves[1].bindings.length").GetInt32().ShouldBe(2);
        host.Eval("AwExport.stateDetail(w, 'card', 'a').moves[0].reads.length").GetInt32().ShouldBe(2);
        host.Eval("AwExport.stateDetail(w, 'card', 'a').moves[0].calls").GetRawText().ShouldBe("""{"guards":[],"do":[]}""");

        var doc = Node("minimal.json");
        doc["types"]![0]!["states"]![0]!["moves"]![0]!["output"] = new JsonObject { ["fields"] = new JsonArray("note") };
        Loaded(doc.ToJsonString()).Eval("w.types[0].states[0].moves[0].fields").GetRawText().ShouldBe("""[{"name":"note","required":false}]""");
    }

    // extra: inputs stay text and a bad shape is refused in the existing style
    [Fact]
    public void Hostile_inputs_stay_text_and_a_bad_inputs_or_reads_shape_is_refused()
    {
        var doc = Node("minimal.json");
        var move = doc["types"]![0]!["states"]![1]!["moves"]![0]!;
        move["do"] = new JsonArray(
            new JsonObject { ["name"] = "a" },
            new JsonObject { ["name"] = "b", ["inputs"] = new JsonObject { ["k"] = Hostile, ["list"] = new JsonArray("</script>", "{{x}}") } },
            new JsonObject { ["name"] = "c", ["inputs"] = "x" });
        var host = new JsHost();

        host.Parse(doc.ToJsonString()).GetProperty("error").GetProperty("problem").GetString()
            .ShouldBe("types[0].states[1].moves[0].do[2].inputs: expected an object.");

        ((JsonObject)move["do"]![2]!).Remove("inputs");
        var loaded = Loaded(doc.ToJsonString());
        loaded.Eval("w.types[0].states[1].moves[0].calls.do[1].inputs").GetRawText().ShouldBe($$$"""{"k":"{{{Hostile}}}","list":["</script>","{{x}}"]}""");
        loaded.Eval("'inputs' in w.types[0].states[1].moves[0].calls.do[0]").GetBoolean().ShouldBeFalse();

        move["claim"] = new JsonObject { ["reads"] = new JsonArray(new JsonObject { ["role"] = 5, ["parts"] = "x" }, "y") };
        host.Parse(doc.ToJsonString()).GetProperty("error").GetProperty("problem").GetString()
            .ShouldBe("types[0].states[1].moves[0].claim.reads[0].role: expected a non-empty string. (2 more problems)");
    }

    // MD-1
    [Fact]
    public void Model_normalizes_display()
    {
        var doc = Node("minimal.json");
        Loaded(doc.ToJsonString()).Eval("w.types[0].display").GetString().ShouldBe("card");

        doc["types"]![0]!["display"] = "Research (spike)";
        Loaded(doc.ToJsonString()).Eval("w.types[0].display").GetString().ShouldBe("Research (spike)");

        doc["types"]![0]!["display"] = 3;
        ValidateProblems(doc).ShouldBe(["types[0].display: expected non-blank text."]);
    }

    // MD-2
    [Fact]
    public void Model_normalizes_derived_and_steps()
    {
        var host = Loaded(Fixture("model-facts.json"));

        Same(host.Eval("w.types[0].derived"), Node("model-facts.json")["types"]![0]!["derived"]!).ShouldBeTrue();
        host.Eval("w.steps['open-worktree']").GetString().ShouldBe("Creates the task's work copy on a new branch from main.");
        host.Eval("Object.keys(w.steps).join()").GetString().ShouldBe("open-worktree,lint");

        var bare = Loaded(Fixture("minimal.json"));
        bare.Eval("w.types[0].derived").GetRawText().ShouldBe("[]");
        bare.Eval("w.steps").GetRawText().ShouldBe("{}");
        bare.Eval("w.steps.constructor === undefined").GetBoolean().ShouldBeTrue();
    }

    // extra: every bad shape of the two new keys names its path, as MD-2 asks for the three it lists
    [Theory]
    [InlineData("types/0", "derived", "{}", "types[0].derived: expected a list.")]
    [InlineData("types/0/derived", "0", "5", "types[0].derived[0]: expected an object.")]
    [InlineData("types/0/derived/0", "name", "5", "types[0].derived[0].name: expected a non-empty string.")]
    [InlineData("types/0/derived/1", "state", "5", "types[0].derived[1].state: expected a non-empty string.")]
    [InlineData("types/0/derived/0", "when", "{}", "types[0].derived[0].when: expected a list.")]
    [InlineData("types/0/derived/0/when", "0", "5", "types[0].derived[0].when[0]: expected an object.")]
    [InlineData("types/0/derived/0/when/0", "children", "\"flag\"", "types[0].derived[0].when[0].children: expected a list of names.")]
    [InlineData("types/0/derived/0/when/0", "any-in", "5", "types[0].derived[0].when[0].any-in: expected a list of names.")]
    [InlineData("types/0/derived/0/when/0", "all-in", "5", "types[0].derived[0].when[0].all-in: expected a list of names.")]
    [InlineData("types/0/derived/0/when/0", "none-in", "5", "types[0].derived[0].when[0].none-in: expected a list of names.")]
    [InlineData("types/0/derived/0/when/0", "min", "\"1\"", "types[0].derived[0].when[0].min: expected a whole number.")]
    [InlineData("types/0/derived/1/when/0", "lease", "true", "types[0].derived[1].when[0].lease: expected a non-empty string.")]
    [InlineData("types/0/derived/2/when/0", "activity", "5", "types[0].derived[2].when[0].activity: expected a non-empty string.")]
    [InlineData("types/0/derived/2/when/0", "outcome", "5", "types[0].derived[2].when[0].outcome: expected a non-empty string.")]
    [InlineData("types/0/derived/2/when/0", "unresolved", "5", "types[0].derived[2].when[0].unresolved: expected true or false.")]
    [InlineData("", "steps", "{}", "steps: expected a list.")]
    [InlineData("steps", "0", "5", "steps[0]: expected an object.")]
    [InlineData("steps/0", "name", null, "steps[0].name: is required.")]
    [InlineData("steps/0", "description", "5", "steps[0].description: expected non-blank text.")]
    public void A_bad_derived_or_steps_shape_gives_one_problem_at_the_key(string path, string key, string? wrong, string expected)
    {
        var doc = Node("model-facts.json");
        var parent = Walk(doc, path);
        if (parent is JsonArray array) array[int.Parse(key)] = JsonNode.Parse(wrong!);
        else if (wrong is null) parent.AsObject().Remove(key);
        else parent[key] = JsonNode.Parse(wrong);

        ValidateProblems(doc).ShouldBe([expected]);
    }
}
