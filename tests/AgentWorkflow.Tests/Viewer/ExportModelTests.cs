using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Flows;
using Json.Schema;
using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// viewer/export-model.js run in Jint: parse, validate, state detail and layout of a workflow export.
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

    // TC2
    [Theory]
    [MemberData(nameof(SampleNames))]
    public void Layout_has_one_box_per_state_inside_the_canvas(string sample)
    {
        var host = Loaded(SampleExport(sample));
        var count = host.Eval("w.types.length").GetInt32();

        for (var t = 0; t < count; t++)
        {
            var type = host.Eval($"w.types[{t}]");
            var layout = host.Eval($"AwExport.layout(w.types[{t}])");
            var states = type.GetProperty("states").EnumerateArray().ToList();
            var nodes = layout.GetProperty("nodes").EnumerateArray().ToList();
            var width = layout.GetProperty("width").GetDouble();
            var height = layout.GetProperty("height").GetDouble();

            nodes.Select(n => n.GetProperty("name").GetString()).ShouldBe(states.Select(s => s.GetProperty("name").GetString()));
            foreach (var n in nodes)
            {
                n.GetProperty("w").GetDouble().ShouldBeGreaterThan(0);
                n.GetProperty("h").GetDouble().ShouldBeGreaterThan(0);
                n.GetProperty("x").GetDouble().ShouldBeGreaterThanOrEqualTo(0);
                n.GetProperty("y").GetDouble().ShouldBeGreaterThanOrEqualTo(0);
                (n.GetProperty("x").GetDouble() + n.GetProperty("w").GetDouble()).ShouldBeLessThanOrEqualTo(width);
                (n.GetProperty("y").GetDouble() + n.GetProperty("h").GetDouble()).ShouldBeLessThanOrEqualTo(height);
            }

            nodes.Where(n => n.GetProperty("initial").GetBoolean()).Select(n => n.GetProperty("name").GetString())
                .ShouldBe([type.GetProperty("initial").GetString()]);
            nodes.Select(n => n.GetProperty("terminal").GetBoolean()).ShouldBe(states.Select(s => s.GetProperty("terminal").GetBoolean()));
        }
    }

    // TC3
    [Fact]
    public void Rank_is_the_shortest_move_distance_and_unreachable_states_come_last()
    {
        var host = Loaded(Fixture("layout-ranks.json"));

        var layout = host.Eval("AwExport.layout(w.types[0])");

        var nodes = layout.GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("name").GetString()!);
        nodes.ToDictionary(n => n.Key, n => n.Value.GetProperty("rank").GetInt32())
            .ShouldBe(new Dictionary<string, int> { ["a"] = 0, ["b"] = 1, ["c"] = 2, ["d"] = 3 }, ignoreOrder: true);
        layout.GetProperty("edges").EnumerateArray().Select(e => $"{e.GetProperty("from").GetString()}>{e.GetProperty("to").GetString()}:{e.GetProperty("side").GetString()}")
            .ShouldBe(["a>b:forward", "b>c:forward", "c>a:back"], ignoreOrder: true);
        new[] { "a", "b", "c", "d" }.Select(n => nodes[n].GetProperty("y").GetDouble()).ShouldBe(new[] { "a", "b", "c", "d" }.Select(n => nodes[n].GetProperty("y").GetDouble()).Order());
        new[] { "a", "b", "c", "d" }.Select(n => nodes[n].GetProperty("y").GetDouble()).Distinct().Count().ShouldBe(4);
    }

    // TC4
    [Fact]
    public void Moves_with_the_same_source_and_target_share_one_arrow()
    {
        var host = Loaded(Fixture("shared-arrow.json"));

        var edges = host.Eval("AwExport.layout(w.types[0]).edges");

        edges.GetArrayLength().ShouldBe(1);
        edges[0].GetProperty("triggers").EnumerateArray().Select(t => t.GetString()).ShouldBe(["x", "y"]);
    }

    // TC5
    [Theory]
    [MemberData(nameof(SampleNames))]
    public void Layout_is_the_same_on_every_run_and_on_a_copy(string sample)
    {
        var host = Loaded(SampleExport(sample));

        host.Eval("w.types.every(t => { const a = JSON.stringify(AwExport.layout(t)); return a === JSON.stringify(AwExport.layout(t)) && a === JSON.stringify(AwExport.layout(JSON.parse(JSON.stringify(t)))); })")
            .GetBoolean().ShouldBeTrue();
    }

    // TC5 (ties)
    [Fact]
    public void Equal_rank_states_keep_declared_order_top_to_bottom()
    {
        var host = Loaded(Fixture("layout-ties.json"));

        var nodes = host.Eval("AwExport.layout(w.types[0]).nodes").EnumerateArray().ToDictionary(n => n.GetProperty("name").GetString()!);

        nodes["q"].GetProperty("rank").GetInt32().ShouldBe(nodes["p"].GetProperty("rank").GetInt32());
        nodes["q"].GetProperty("y").GetDouble().ShouldBeLessThan(nodes["p"].GetProperty("y").GetDouble());
        host.Eval("JSON.stringify(AwExport.layout(w.types[0])) === JSON.stringify(AwExport.layout(JSON.parse(JSON.stringify(w.types[0]))))").GetBoolean().ShouldBeTrue();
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
        move.GetProperty("fields").GetRawText().ShouldBe("""[{"name":"note","title":"Note field","description":"What happened."}]""");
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
            [{"name":"nested","title":"Nested title","description":"Nested description."},{"name":"topwins","title":"Top title","description":"Nested wins here."},{"name":"firstwins","title":"First title","description":"Second description."}]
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
        move.GetProperty("fields").GetRawText().ShouldBe("""[{"name":"note"}]""");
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

    // TC10
    [Fact]
    public void Unknown_keys_are_ignored()
    {
        var plain = Node("explained.json");
        var noisy = Node("explained.json");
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
    [InlineData("version-2", "export format version 2 is not supported (this viewer reads 1).")]
    [InlineData("version-missing", null)]
    [InlineData("version-string", null)]
    public void Wrong_format_or_version_is_refused_alone(string row, string? expected)
    {
        var doc = Node("minimal.json");
        switch (row)
        {
            case "format-missing": doc.AsObject().Remove("format"); break;
            case "format-other": doc["format"] = "other"; break;
            case "version-2": doc["formatVersion"] = 2; break;
            case "version-missing": doc.AsObject().Remove("formatVersion"); break;
            default: doc["formatVersion"] = "1"; break;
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

        var detail = host.Eval("AwExport.stateDetail(w, 'constructor', w.types[0].initial)");
        detail.GetProperty("name").GetString().ShouldBe(Hostile);
        detail.GetProperty("description").GetString().ShouldBe(Hostile);
        var move = detail.GetProperty("moves")[0];
        move.GetProperty("trigger").GetString().ShouldBe(Hostile);
        move.GetProperty("description").GetString().ShouldBe(Hostile);
        move.GetProperty("roles")[0].GetString().ShouldBe(Hostile);
        move.GetProperty("fields").GetRawText().ShouldBe($$"""[{"name":"{{Hostile}}","title":"{{Hostile}}","description":"{{Hostile}}"}]""");
        move.GetProperty("writes").GetRawText().ShouldBe($$"""[{"part":"{{Hostile}}","title":"{{Hostile}}","description":"{{Hostile}}"}]""");
        host.Eval("AwExport.layout(w.types[0]).nodes.map(n => n.name)").EnumerateArray().Select(n => n.GetString()).ShouldBe([Hostile, "__proto__"]);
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
    public void Export_over_the_state_cap_is_refused_before_any_layout()
    {
        var host = new JsHost();
        host.Run("globalThis.calls = 0; const real = AwExport.layout; AwExport.layout = function () { calls++; return real.apply(this, arguments); };");

        var result = host.Parse(ExportWithStates(600, 401), "kanban.json");

        result.GetProperty("ok").GetBoolean().ShouldBeFalse();
        result.GetProperty("error").GetProperty("source").GetString().ShouldBe("kanban.json");
        result.GetProperty("error").GetProperty("problem").GetString().ShouldBe(CapMessage(1001));
        result.TryGetProperty("workflow", out _).ShouldBeFalse();
        host.Eval("calls").GetInt32().ShouldBe(0);
    }

    // TC59
    [Fact]
    public void Export_at_the_state_cap_is_accepted_and_laid_out_in_full()
    {
        var host = Loaded(ExportWithStates(600, 400));

        host.Eval("r.ok").GetBoolean().ShouldBeTrue();
        host.Eval("AwExport.layout(w.types[0]).nodes.length").GetInt32().ShouldBe(600);
        host.Eval("AwExport.layout(w.types[1]).nodes.length").GetInt32().ShouldBe(400);
        host.Eval("w.types.reduce((n, t) => n + AwExport.layout(t).nodes.length, 0)").GetInt32().ShouldBe(1000);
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
            case "string": doc["formatVersion"] = "1"; break;
            case "null": doc["formatVersion"] = null; break;
            default: doc["formatVersion"] = true; break;
        }

        var result = new JsHost().Parse(doc.ToJsonString());

        result.GetProperty("error").GetProperty("problem").GetString().ShouldBe("not a workflow export: formatVersion must be the number 1.");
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
            .ShouldBe(["choose", "layout", "parse", "stateDetail", "validate"]);
    }
}
