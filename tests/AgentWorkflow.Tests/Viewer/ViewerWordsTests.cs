using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Definitions;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Flows;
using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// viewer/viewer-words.js run in Jint over normalized workflows: hand-made for exact sentences, the shipped exports for coverage.
public sealed class ViewerWordsTests
{
    private static readonly string Fixtures = Path.Combine(SourceTree.Root, "tests", "fixtures", "workflow-viewer");

    // Pieces rendered with a mark per kind: <type>, {state}, @role.
    private const string Render = """
        globalThis.render = ps => ps.map(p => 'text' in p ? p.text : 'type' in p ? '<' + p.type + '>' : 'state' in p ? '{' + p.state + '}' : '@' + p.role).join('');
        """;

    private const string Parts = """
        [{"name":"criteria","title":"Acceptance Criteria"},{"name":"test-plan","title":"Test Plan"},{"name":"scope","title":"Scope"},{"name":"description","title":"Description"},{"name":"plain"}]
        """;

    private static JsHost Host()
    {
        var host = new JsHost("export-model.js", "viewer-graph.js", "viewer-words.js");
        host.Run(Render);
        return host;
    }

    private static JsHost Host(string workflowJson)
    {
        var host = Host();
        host.Run($"globalThis.wf = JSON.parse({JsHost.Literal(workflowJson)});");
        return host;
    }

    private static JsHost Exported(string path)
    {
        var host = Host();
        host.Run($"globalThis.wf = AwExport.parse({JsHost.Literal(WorkflowExportTests.Export(path))}, 'x.json').workflow;");
        return host;
    }

    private static IEnumerable<string> Samples() =>
        Directory.GetFiles(Path.Combine(SourceTree.Root, "samples"), "*.workflow.yaml")
            .Concat(Directory.GetFiles(Path.Combine(SourceTree.Root, "samples", "features"), "*.workflow.yaml"));

    private static string Call(string name, string? inputs) =>
        inputs is null ? $$"""{"name":{{JsHost.Literal(name)}}}""" : $$"""{"name":{{JsHost.Literal(name)}},"inputs":{{inputs}}}""";

    private static string Move(string trigger, string guards = "", string steps = "", string? to = null, string? on = null, string roles = "\"r1\"", string? fires = null) =>
        $$$"""{"trigger":{{{JsHost.Literal(trigger)}}}{{{(to is null ? "" : ",\"to\":" + JsHost.Literal(to))}}}{{{(on is null ? "" : ",\"on\":" + JsHost.Literal(on))}}}{{{(fires is null ? "" : ",\"fires\":" + JsHost.Literal(fires))}}},"returns":false,"roles":[{{{roles}}}],"binds":[],"files":[],"reads":[],"calls":{"guards":[{{{guards}}}],"do":[{{{steps}}}]}}""";

    private static string State(string name, params string[] moves) =>
        $$"""{"name":{{JsHost.Literal(name)}},"terminal":false,"moves":[{{string.Join(",", moves)}}]}""";

    private static string Type(string name, params string[] states) =>
        $$"""{"name":{{JsHost.Literal(name)}},"initial":"a","derived":[],"states":[{{string.Join(",", states)}}]}""";

    private static string Workflow(params string[] types) => $$"""{"id":"w","roles":["r1"],"parts":{{Parts}},"steps":{},"types":[{{string.Join(",", types)}}]}""";

    private static string OneMove(string move) => Workflow(Type("t", State("a", move)));

    private static (string Sentence, bool Known) Condition(string name, string? inputs)
    {
        var host = Host(OneMove(Move("go", Call(name, inputs))));
        var row = host.Eval("AwWords.conditions(wf, 't', wf.types[0].states[0].moves[0]).map(c => ({ s: render(c.pieces), k: c.known }))")[0];
        return (row.GetProperty("s").GetString()!, row.GetProperty("k").GetBoolean());
    }

    private const string Scoped = """{"set":"docs","patterns":["docs/**/*.md","*.md"],"part":"scope"}""";

    private static string Holds(string facet, string property, string title, string predicate = "holds") => new JsonObject
    {
        ["facet"] = facet,
        ["predicate"] = predicate,
        ["arg"] = new JsonObject
        {
            ["schema"] = new JsonObject { ["required"] = new JsonArray(facet), ["properties"] = new JsonObject { [facet] = JsonNode.Parse(property) } },
            ["parts"] = new JsonObject { [facet] = new JsonObject { ["title"] = title } },
        },
    }.ToJsonString();

    private static string Constraints(params string[] constraints) => $$"""{"constraints":[{{string.Join(",", constraints)}}]}""";

    public static TheoryData<string, string?, string> Sentences()
    {
        var data = new TheoryData<string, string?, string>
        {
            // WD-C1..C3
            { "lease-free", """{"actor":"$actor"}""", "No one holds the claim" },
            { "lease-claimed-by", """{"actor":"$actor"}""", "The caller holds the claim" },
            { "lease-expired", null, "The claim has expired" },
            // WD-C4
            { "children-all-in", """{"types":["task"],"states":["done","obsolete"],"min":1}""", "Every <task> is {done} or {obsolete} (at least 1)" },
            { "children-all-in", """{"types":["task"],"states":["done","obsolete"],"min":3}""", "Every <task> is {done} or {obsolete} (at least 3)" },
            { "children-all-in", """{"types":["task"],"states":["done","obsolete"],"min":0}""", "Every <task> is {done} or {obsolete}" },
            { "children-all-in", """{"types":["task","bug"],"states":["done"],"min":0}""", "Every <task> or <bug> is {done}" },
            { "children-all-in", """{"states":["a","b","c"],"min":0}""", "Every item underneath is {a}, {b} or {c}" },
            // WD-C5, C6
            { "children-any-in", """{"types":["code-review"],"states":["passed"],"min":0}""", "Some <code-review> is {passed}" },
            { "children-any-in", """{"types":["code-review"],"states":["passed"],"min":2}""", "Some <code-review> is {passed} (at least 2)" },
            { "children-none-in", """{"types":["flag"],"states":["open"],"min":0}""", "No <flag> is {open}" },
            // WD-C7
            { "parent-in", """{"states":["test-planned","in-progress"]}""", "The parent is {test-planned} or {in-progress}" },
            // WD-C8
            { "deps-satisfied", """{"link":"depends-on","satisfying":{"story":["done"]}}""", "Every depends-on link points to a <story> in {done}" },
            { "deps-satisfied", """{"link":"depends-on","satisfying":{"story":["done"],"task":["merged"]}}""", "Every depends-on link points to a <story> in {done} or a <task> in {merged}" },
            { "deps-satisfied", """{"link":"depends-on","ancestors":true,"satisfying":{"story":["done"]}}""", "Every depends-on link points to a <story> in {done}, for the parent chain too" },
            // WD-C9
            { "compare", """{"left":"$output.outcome","op":"==","right":"clean"}""", "The submitted outcome is clean" },
            { "compare", """{"left":"$output.outcome","op":"!=","right":"clean"}""", "The submitted outcome is not clean" },
            { "compare", """{"left":"$output.size","op":"<","right":3}""", "The submitted size is less than 3" },
            { "compare", """{"left":"$output.size","op":"<=","right":3}""", "The submitted size is at most 3" },
            { "compare", """{"left":"$output.size","op":">","right":3}""", "The submitted size is more than 3" },
            { "compare", """{"left":"$output.size","op":">=","right":3}""", "The submitted size is at least 3" },
            // WD-C10..C12
            { "output-requires", """{"keys":["activities"],"output":"$output"}""", "The submission includes activities" },
            { "output-requires", """{"keys":["activities","outcome"],"output":"$output"}""", "The submission includes activities and outcome" },
            { "output-valid", """{"output":"$output","schema":{"type":"object","additionalProperties":false}}""", "Nothing is submitted" },
            { "output-valid", """{"output":"$output","schema":{"type":"object","additionalProperties":false,"properties":{"x":{}}}}""", "The submission matches the move's output form" },
            { "output-valid", """{"output":"$output","schema":{"type":"object"}}""", "The submission matches the move's output form" },
            { "part-has", """{"part":"description","info":{"title":"Description"}}""", "Description is filled in" },
            // WD-C13: shipped schemas also carry `type`.
            { "part-holds", Constraints(Holds("criteria", """{"type":"array","minItems":1}""", "Acceptance Criteria")), "Acceptance Criteria has at least 1 entry" },
            { "part-holds", Constraints(Holds("criteria", """{"minItems":3}""", "Acceptance Criteria")), "Acceptance Criteria has at least 3 entries" },
            { "part-holds", Constraints(Holds("test-plan", """{"type":"string","pattern":"\\S"}""", "Test Plan")), "Test Plan is filled in" },
            // WD-C14, C15
            { "no-unresolved", """{"kind":"review-pass"}""", "No review-pass record is left open" },
            { "ids-are-children", """{"output":"$output","name":"stale"}""", "Every id in stale is an item underneath this one" },
            // WD-C16
            { "link-targets-valid", """{"property":"items","links":["depends-on"],"same-parent":true,"satisfiable":true,"blocked":{"flag":["closed"]}}""", "Each depends-on link in items names an item under the same parent that can still be satisfied, and not a <flag> in {closed}" },
            { "link-targets-valid", """{"property":"items","links":["depends-on"],"same-parent":false,"satisfiable":true,"blocked":{"flag":["closed"]}}""", "Each depends-on link in items names an item that can still be satisfied, and not a <flag> in {closed}" },
            { "link-targets-valid", """{"property":"items","links":["depends-on"],"same-parent":true,"satisfiable":false,"blocked":{"flag":["closed"]}}""", "Each depends-on link in items names an item under the same parent, and not a <flag> in {closed}" },
            { "link-targets-valid", """{"property":"items","links":["depends-on"],"same-parent":true,"satisfiable":true}""", "Each depends-on link in items names an item under the same parent that can still be satisfied" },
            // WD-C17, C18
            { "log-entered", """{"state":"in-review","max":3,"reset-on":["needs-human"]}""", "Entered {in-review} fewer than 3 times since the last {needs-human}" },
            { "log-entered", """{"state":"in-review","max":3}""", "Entered {in-review} fewer than 3 times" },
            { "log-reached", """{"state":"in-review","min":3,"reset-on":["needs-human"]}""", "Entered {in-review} at least 3 times since the last {needs-human}" },
            // WD-C19: shipped finding reviews use `of: parent`, and `covers` is optional.
            { "review-valid", """{"output":"$output","mode":"activity-records","covers":"criteria","key":"id","of":"item"}""", "The submitted review covers every entry of Acceptance Criteria by id" },
            { "review-valid", """{"output":"$output","mode":"activity-records","covers":"criteria","key":"id","of":"parent"}""", "The submitted review covers every entry of the parent's Acceptance Criteria by id" },
            { "review-valid", """{"output":"$output","mode":"activity-records","of":"parent"}""", "The submitted review is valid for the parent" },
            { "review-valid", """{"output":"$output","mode":"child-items","of":"item"}""", "The submitted review is valid" },
            // WD-C20..C22
            { "scope-within", Scoped, "Every path in Scope is inside docs (docs/**/*.md, *.md)" },
            { "scope-outside", Scoped, "Some path in Scope is outside docs (docs/**/*.md, *.md), or Scope is empty" },
            { "scope-allows", """{"path":"src/a.cs"}""", "src/a.cs is inside Scope" },
        };
        return data;
    }

    // WD-C1..WD-C22
    [Theory]
    [MemberData(nameof(Sentences))]
    public void A_condition_reads_as_a_sentence(string name, string? inputs, string expected) => Condition(name, inputs).ShouldBe((expected, true));

    public static TheoryData<string, string> Unworded() => new()
    {
        // WD-C9
        { "compare", """{"left":"$item.priority","op":"==","right":1}""" },
        { "compare", """{"left":"$output.outcome","op":"~","right":1}""" },
        // WD-C13: another predicate, another schema, or several constraints.
        { "part-holds", Constraints(Holds("criteria.id", "true", "Acceptance Criteria", "unique")) },
        { "part-holds", Constraints(Holds("criteria", """{"minItems":1,"maxItems":2}""", "Acceptance Criteria")) },
        { "part-holds", Constraints(Holds("test-plan", """{"type":"string","pattern":"^x"}""", "Test Plan")) },
        { "part-holds", Constraints(Holds("criteria", """{"minItems":1}""", "Acceptance Criteria"), Holds("test-plan", """{"pattern":"\\S"}""", "Test Plan")) },
    };

    // AC6
    [Theory]
    [MemberData(nameof(Unworded))]
    public void A_condition_with_unworded_inputs_keeps_its_name(string name, string inputs) => Condition(name, inputs).ShouldBe((name, false));

    // WD-4
    [Fact]
    public void An_unknown_condition_is_kept_in_place()
    {
        var guards = string.Join(",",
            Call("parent-in", """{"states":["done"]}"""), Call("frobnicate", """{"x":1}"""), Call("compare", """{"left":"$item.priority","op":"==","right":1}"""));
        var host = Host(OneMove(Move("go", guards)));

        var rows = host.Eval("AwWords.conditions(wf, 't', wf.types[0].states[0].moves[0])");

        rows.GetRawText().ShouldBe("""[{"pieces":[{"text":"The parent is "},{"state":"done"}],"known":true},{"pieces":[{"text":"frobnicate"}],"known":false},{"pieces":[{"text":"compare"}],"known":false}]""");
    }

    // WD-3
    [Fact]
    public void Every_shipped_condition_is_worded_without_raw_data()
    {
        var problems = new List<string>();
        foreach (var sample in Samples())
        {
            var rows = Exported(sample).Eval("""
                wf.types.flatMap(t => t.states.flatMap(s => s.moves.flatMap(m => AwWords.conditions(wf, t.name, m).map((c, i) =>
                  ({ name: m.calls.guards[i].name, known: c.known, texts: c.pieces.filter(p => 'text' in p).map(p => p.text) })))))
                """);
            foreach (var row in rows.EnumerateArray())
            {
                var name = row.GetProperty("name").GetString()!;
                var texts = row.GetProperty("texts").EnumerateArray().Select(t => t.GetString()!).ToList();
                var raw = new[] { name, "==", "!=", "$output", "$actor", "{", "[", "]", "undefined", "null" };
                if (!row.GetProperty("known").GetBoolean() || texts.Any(t => raw.Any(t.Contains))) problems.Add($"{Path.GetFileName(sample)}: {name}: {string.Join("|", texts)}");
            }
        }

        problems.Distinct().ShouldBeEmpty();
    }

    // WD-5
    [Fact]
    public void Every_engine_condition_has_wording()
    {
        var readers = EngineWorld.Sources(new SystemClock()).SelectMany(s => s.Specs()).Where(s => s.Effect == Effect.Reads).Select(s => s.Name);
        var lowered = ProductYamlLoader.GuardConditions.Values.Concat(ProductYamlLoader.InjectedConditions.Values).SelectMany(v => v);
        var names = readers.Concat(lowered).Distinct(StringComparer.Ordinal).ToList();
        var host = Host();

        var missing = names.Where(n => !host.Eval($"AwWords.known({JsHost.Literal(n)})").GetBoolean()).ToList();

        missing.ShouldBeEmpty();
        host.Eval("['frobnicate', 'toString', '__proto__'].map(n => AwWords.known(n))").GetRawText().ShouldBe("[false,false,false]");
    }

    [Theory]
    [InlineData("transition", "{}", "changes the state")]
    [InlineData("set-field", "{\"name\":\"priority\"}", "sets priority")]
    [InlineData("set-field", "{}", "sets a field")]
    [InlineData("emit", "{\"event\":\"ping\"}", "raises ping")]
    [InlineData("emit-effect", "{}", "changes related items")]
    [InlineData("apply-effect", "{}", "applies the changes another move sent")]
    [InlineData("lease-take", "{}", "takes the claim")]
    [InlineData("assign", "{}", "assigns the item")]
    [InlineData("unassign", "{}", "clears the assignment")]
    [InlineData("add-link", "{}", "adds a link")]
    [InlineData("log-activity", "{}", "adds a history record")]
    [InlineData("resolve-activities", "{}", "closes open records")]
    [InlineData("resolve-cited", "{}", "closes the cited records")]
    [InlineData("record-activities", "{}", "records the submitted entries")]
    [InlineData("record-review", "{}", "records the review")]
    [InlineData("file-children", "{}", "files the submitted items underneath")]
    [InlineData("create-children", "{}", "creates items underneath")]
    [InlineData("part-add", "{}", "adds to a part")]
    [InlineData("part-set", "{}", "writes a part")]
    [InlineData("write-parts", "{}", "writes the submitted parts")]
    [InlineData("return", "{}", "goes back to the earlier state")]
    public void A_built_in_step_has_engine_wording(string name, string inputs, string phrase)
    {
        var host = Host("""{"steps":{},"types":[]}""");

        host.Eval($"AwWords.step(wf, {{ name: '{name}', inputs: {inputs} }}).phrase").GetString().ShouldBe(phrase);
    }

    [Fact]
    public void Every_engine_step_has_wording()
    {
        var names = EngineWorld.Sources(new SystemClock()).SelectMany(s => s.Specs()).Where(s => s.Effect != Effect.Reads).Select(s => s.Name).ToList();
        var host = Host("""{"steps":{},"types":[]}""");

        var missing = names.Where(n => !host.Eval($"'phrase' in AwWords.step(wf, {{ name: {JsHost.Literal(n)} }})").GetBoolean()).ToList();

        names.ShouldContain("write-parts");
        missing.ShouldBeEmpty();
    }

    // WD-6, WD-7
    [Fact]
    public void A_step_reads_as_its_name_and_phrase()
    {
        var host = Host("""{"steps":{"open-worktree":"Opens a worktree.","lease-release":"Author text."},"types":[]}""");
        string Step(string call) => host.Eval($"AwWords.step(wf, {call})").GetRawText();

        Step("{ name: 'lease-release' }").ShouldBe("""{"name":"lease-release","phrase":"releases the claim"}""");
        Step("{ name: 'emit-to-parent', inputs: { event: 'settled' } }").ShouldBe("""{"name":"emit-to-parent","phrase":"sends settled to the parent"}""");
        Step("{ name: 'emit-to', inputs: { event: 'ping' } }").ShouldBe("""{"name":"emit-to","phrase":"sends ping to the named item"}""");
        Step("{ name: 'open-worktree' }").ShouldBe("""{"name":"open-worktree","phrase":"Opens a worktree."}""");
        Step("{ name: 'lint' }").ShouldBe("""{"name":"lint"}""");
        Step("{ name: 'toString' }").ShouldBe("""{"name":"toString"}""");
    }

    private static string[] Effects(params string[] inputs)
    {
        var steps = string.Join(",", inputs.Select(i => Call("emit-effect", i)).Append(Call("lease-release", null)));
        var host = Host(OneMove(Move("go", steps: steps)));
        var rows = host.Eval("AwWords.effects(wf, 't', wf.types[0].states[0].moves[0]).map(render)");
        return [.. rows.EnumerateArray().Select(e => e.GetString()!)];
    }

    // WD-8
    [Theory]
    [InlineData("""{"target":"children","types":["task"],"states":["backlog","doing"],"fire":"obsoleted"}""", "Runs \"obsoleted\" on items underneath (<task>) in {backlog} or {doing}")]
    [InlineData("""{"target":"siblings","types":["task"],"states":["backlog"],"set":{"priority":1}}""", "Sets priority to 1 on sibling items (<task>) in {backlog}")]
    [InlineData("""{"target":"related","relation":"required-by","record":{"kind":"dev-note","outcome":"upstream-done","note":"n"}}""", "Adds a dev-note record (upstream-done) to required-by items")]
    [InlineData("""{"target":"self","set":{"urgent":false}}""", "Sets urgent to false on this item")]
    [InlineData("""{"target":"self","set":{"priority":{"var":"output.priority"}},"output":"$output"}""", "Sets priority to the submitted priority on this item")]
    [InlineData("""{"target":"parent","fire":"wake"}""", "Runs \"wake\" on the parent")]
    [InlineData("""{"target":"children","types":["task"],"set":{"estimate":{"if":[true,1,2]},"team":"platform"}}""", "Sets estimate to a computed value and team to platform on items underneath (<task>)")]
    [InlineData("""{"target":"children","types":["task"],"named":"$output.stale","fire":"obsoleted","output":"$output"}""", "Runs \"obsoleted\" on items underneath (<task>) named in stale")]
    [InlineData("""{"target":"self","record":{"kind":"audit"},"fire":"wake"}""", "Runs \"wake\" on this item; adds an audit record to this item")]
    public void An_effect_says_what_changes_and_where(string inputs, string expected) => Effects(inputs).ShouldBe([expected]);

    // WD-9
    [Fact]
    public void Effects_keep_their_order_and_name_every_type() =>
        Effects("""{"target":"children","types":["task","bug"],"fire":"obsoleted"}""", """{"target":"parent","fire":"wake"}""")
            .ShouldBe(["Runs \"obsoleted\" on items underneath (<task> or <bug>)", "Runs \"wake\" on the parent"]);

    private static string Fire(string inputs) => Call("emit-effect", inputs);

    private static string Causes(JsHost host, string type, string state, string trigger)
    {
        var find = $"wf.types.find(t => t.name === '{type}').states.find(s => s.name === '{state}').moves.find(m => m.trigger === '{trigger}')";
        return host.Eval($"AwWords.causes(wf, '{type}', {find})").GetRawText();
    }

    // WD-10
    [Fact]
    public void A_system_move_says_what_causes_it()
    {
        const string system = "\"system\"";
        var release = Call("lease-release", null);
        // `push` fires as well as sets, so it arrives as a fired trigger only.
        var host = Host(Workflow(
            Type("story",
                State("in-progress", Move("cancel", steps: Fire("""{"target":"children","types":["task"],"states":["doing"],"fire":"obsoleted"}"""), to: "gone")),
                State("elsewhere", Move("drop", steps: Fire("""{"target":"children","types":["bug"],"fire":"obsoleted"}"""), to: "gone")),
                State("late",
                    Move("note", steps: Fire("""{"target":"children","types":["task"],"states":["waiting"],"set":{"priority":1}}""")),
                    Move("push", steps: Fire("""{"target":"children","types":["task"],"fire":"drop","set":{"priority":1}}""")))),
            Type("task",
                State("doing",
                    Move("obsoleted", to: "gone", roles: system, steps: release),
                    Move("effect-fire", to: "gone", on: "effect-fire", roles: system, fires: "obsoleted", steps: release)),
                State("unfired", Move("effect-fire", to: "gone", on: "effect-fire", roles: system, fires: "nobody")),
                State("waiting",
                    Move("finish", steps: Fire("""{"target":"siblings","types":["task"],"fire":"wake"}""")),
                    Move("effect", on: "effect", roles: system, steps: Call("apply-effect", null)),
                    Move("wake", roles: system),
                    Move("expire", on: "lease-expired", roles: system),
                    Move("settle", on: "child-settled", roles: system),
                    Move("idle", roles: system),
                    Move("effect-fire", to: "nowhere", on: "effect-fire", roles: system)))));
        const string cancel = """{"type":"story","state":"in-progress","trigger":"cancel","move":0}""";

        Causes(host, "task", "doing", "obsoleted").ShouldBe($$"""{"firedBy":[{{cancel}}]}""");
        Causes(host, "task", "doing", "effect-fire").ShouldBe($$"""{"event":"Runs when another move fires \"obsoleted\" on this item","firedBy":[{{cancel}}]}""");
        Causes(host, "task", "waiting", "wake").ShouldBe("""{"firedBy":[{"type":"task","state":"waiting","trigger":"finish","move":0}]}""");
        Causes(host, "task", "waiting", "effect").ShouldBe("""{"event":"Runs when another move's effect reaches this item","firedBy":[{"type":"story","state":"late","trigger":"note","move":0}]}""");
        Causes(host, "task", "waiting", "expire").ShouldBe("""{"event":"Runs when the claim expires","firedBy":[]}""");
        Causes(host, "task", "waiting", "settle").ShouldBe("""{"event":"Runs when an item underneath settles","firedBy":[]}""");
        Causes(host, "task", "waiting", "idle").ShouldBe("""{"event":"no automatic trigger","firedBy":[]}""");
        Causes(host, "task", "waiting", "effect-fire").ShouldBe("""{"event":"no automatic trigger","firedBy":[]}""");
        Causes(host, "task", "unfired", "effect-fire").ShouldBe("""{"event":"no automatic trigger","firedBy":[]}""");
    }

    // A command after-step with `fire:` submits that trigger on the same item, in the state the move left it in. An effect that runs such a
    // move arrives as `effect-fire`, which runs the same after-step.
    [Theory]
    [InlineData("task", "merging", "merged", "task/backlog/submitted-light task/in-review/approved task/merging/merge-retried")]
    [InlineData("task", "merging", "merge-refused", "task/backlog/submitted-light task/in-review/approved task/merging/merge-retried")]
    [InlineData("task", "obsolete", "cleanup-skipped",
        "task/awaiting-decision/effect-fire task/awaiting-decision/obsoleted task/backlog/effect-fire task/backlog/obsoleted task/backlog/retired "
        + "task/in-review/effect-fire task/in-review/obsoleted task/merging/effect-fire task/merging/obsoleted")]
    [InlineData("story", "done", "cleanup-skipped", "story/merging/landed story/merging/quick-landed")]
    public void A_move_fired_by_an_after_step_names_its_senders(string type, string state, string trigger, string expected)
    {
        var host = Exported(Path.Combine(SourceTree.Root, "samples", "agentworkflow.workflow.yaml"));
        var find = $"wf.types.find(t => t.name === '{type}').states.find(s => s.name === '{state}').moves.find(m => m.trigger === '{trigger}')";

        var said = host.Eval($"(c => ({{ event: c.event || '', from: c.firedBy.map(s => s.type + '/' + s.state + '/' + s.trigger).sort().join(' ') }}))(AwWords.causes(wf, '{type}', {find}))");

        said.GetProperty("from").GetString().ShouldBe(expected);
        said.GetProperty("event").GetString().ShouldBe("");
    }

    // WD-10: every shipped effect-fire move names its trigger. Some have no sender in their workflow (a shared action on a type nothing fires at).
    [Fact]
    public void Every_shipped_fired_move_names_its_trigger()
    {
        var problems = new List<string>();
        var sent = 0;
        foreach (var sample in Samples())
        {
            var rows = Exported(sample).Eval("""
                wf.types.flatMap(t => t.states.flatMap(s => s.moves.filter(m => m.on === 'effect-fire').map(m => {
                  const c = AwWords.causes(wf, t.name, m);
                  const sent = c.firedBy.length > 0;
                  const worded = sent ? c.event.includes('"' + m.fires + '"') : c.event === 'no automatic trigger';
                  return { at: t.name + '/' + s.name + '/' + m.trigger, ok: typeof m.fires === 'string' && worded, sent };
                })))
                """);
            sent += rows.EnumerateArray().Count(r => r.GetProperty("sent").GetBoolean());
            problems.AddRange(rows.EnumerateArray().Where(r => !r.GetProperty("ok").GetBoolean()).Select(r => Path.GetFileName(sample) + ":" + r.GetProperty("at").GetString()));
        }

        sent.ShouldBeGreaterThan(0);
        problems.ShouldBeEmpty();
    }

    // WD-12
    [Fact]
    public void Derived_labels_read_as_sentences()
    {
        const string rules = """
            [{"name":"blocked","when":[{"children":["flag"],"any-in":["open"],"min":1}]},
             {"name":"merging","state":"merging","when":[{"lease":"held"}]},
             {"name":"landed","when":[{"activity":"merge","outcome":"clean"}]}]
            """;
        var host = Host($$"""{"parts":[],"types":[{"name":"t","derived":{{rules}}},{"name":"u","derived":[]}]}""");
        string Labels(string type, string state) =>
            host.Eval($"AwWords.labels(wf, '{type}', '{state}').map(l => l.name + ': ' + l.when.map(render).join(' & '))").GetRawText();
        const string blocked = "\"blocked: Some <flag> is {open} (at least 1)\"";
        const string landed = "\"landed: The last merge record's outcome is clean\"";

        Labels("t", "merging").ShouldBe($"[{blocked},\"merging: The claim is held\",{landed}]");
        Labels("t", "open").ShouldBe($"[{blocked},{landed}]");
        Labels("u", "open").ShouldBe("[]");
    }

    [Theory]
    [InlineData("""{"lease":"free"}""", "No one holds the claim")]
    [InlineData("""{"activity":"merge"}""", "There is a merge record")]
    [InlineData("""{"activity":"merge","unresolved":true}""", "The last merge record is still open")]
    [InlineData("""{"activity":"merge","outcome":"clean","unresolved":true}""", "The last merge record's outcome is clean and it is still open")]
    [InlineData("""{"children":["task"],"all-in":["done"],"min":0}""", "Every <task> is {done}")]
    [InlineData("""{"children":["task"],"none-in":["done"]}""", "No <task> is {done}")]
    [InlineData("""{"surprise":1}""", "surprise")]
    public void A_derived_condition_reads_as_a_sentence(string condition, string expected)
    {
        var host = Host($$"""{"parts":[],"types":[{"name":"t","derived":[{"name":"x","when":[{{condition}}]}]}]}""");

        host.Eval("AwWords.labels(wf, 't', 's')[0].when.map(render)").EnumerateArray().Single().GetString().ShouldBe(expected);
    }

    // WD-13
    [Fact]
    public void A_state_names_the_record_kinds_it_closes()
    {
        var note = Call("resolve-activities", """{"kind":"dev-note"}""");
        var host = Host(Workflow(Type("t",
            State("a", Move("x", steps: note), Move("y", steps: note + "," + Call("resolve-activities", """{"kind":"review-note"}"""))),
            State("b", Move("z")))));

        host.Eval("AwWords.closes(wf, 't', 'a')").GetRawText().ShouldBe("""["dev-note","review-note"]""");
        host.Eval("AwWords.closes(wf, 't', 'b')").GetRawText().ShouldBe("[]");
    }

    // WD-13
    [Fact]
    public void Cited_records_count_among_the_closed_kinds()
    {
        var cited = Call("resolve-cited", """{"kinds":["dev-note"],"also":["review-note"]}""");
        var direct = Call("resolve-activities", """{"kind":"dev-note"}""");
        var host = Host(Workflow(Type("t", State("a", Move("x", steps: cited + "," + direct)))));

        host.Eval("AwWords.closes(wf, 't', 'a')").GetRawText().ShouldBe("""["dev-note","review-note"]""");
    }

    // WD-13
    [Fact]
    public void A_shipped_review_state_names_its_cited_and_bare_kinds()
    {
        var host = Exported(Path.Combine(SourceTree.Root, "samples", "features", "17-review-and-findings.workflow.yaml"));

        host.Eval("AwWords.closes(wf, 'story', 'backlog')").GetRawText().ShouldBe("""["dev-note","review-pass"]""");
    }

    // Every AwWords result over every type, state and move, as one JSON document.
    private const string Everything = """
        wf.types.map(t => ({
          states: t.states.map(s => ({
            labels: AwWords.labels(wf, t.name, s.name),
            closes: AwWords.closes(wf, t.name, s.name),
            moves: s.moves.map(m => ({
              conditions: AwWords.conditions(wf, t.name, m),
              steps: m.calls.guards.concat(m.calls.do).map(c => AwWords.step(wf, c)),
              effects: AwWords.effects(wf, t.name, m),
              causes: AwWords.causes(wf, t.name, m),
            })),
          })),
        }))
        """;

    private static readonly (string From, string To)[] Renames =
    [
        ("zork", "quux"), ("Zork", "Quux"), ("blip", "flop"), ("alpha", "gamma"), ("beta", "delta"), ("omega", "sigma"),
        ("gnome", "elf"), ("troll", "orc"), ("zap", "pow"), ("zip", "wham"),
    ];

    private static string Renamed(string text) => Renames.Aggregate(text, (t, r) => t.Replace(r.From, r.To, StringComparison.Ordinal));

    // Every engine-written string: text pieces, causes events and engine step phrases.
    private static IEnumerable<string> Written(JsonNode? node) => node switch
    {
        JsonObject o => o.SelectMany(p => p.Key is "text" or "event" or "phrase" ? [p.Value!.GetValue<string>()] : Written(p.Value)),
        JsonArray a => a.SelectMany(Written),
        _ => [],
    };

    // WD-11
    [Fact]
    public void An_own_workflow_is_explained_from_its_export_alone()
    {
        var zork = File.ReadAllText(Path.Combine(Fixtures, "words-zork.json"));
        var first = Host(zork).Eval(Everything).GetRawText();
        var second = Host(Renamed(zork)).Eval(Everything).GetRawText();
        var written = Written(JsonNode.Parse(first)).ToList();

        second.ShouldBe(Renamed(first));
        // Whole words, case-sensitive: the part title `Zork part` is the author's own text, a type name is never written lower case.
        var names = "zork|blip|alpha|beta|omega|gnome|troll";
        var probe = "story|spike|analyst|architect|qa|dev|backlog|architected|in-review|test-planned";
        written.Where(t => Regex.IsMatch(t, $@"(?<![\w-])({names}|{probe})(?![\w-])")).ShouldBeEmpty();
        written.Count.ShouldBeGreaterThan(30);
        first.ShouldNotContain("\"known\":false");
    }
}
