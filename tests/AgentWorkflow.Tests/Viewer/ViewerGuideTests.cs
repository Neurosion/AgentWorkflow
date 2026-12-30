using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Flows;
using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// viewer/viewer-guide.js run in Jint over normalized workflows: hand-made for exact results, shipped exports for relations and symbols.
public sealed class ViewerGuideTests
{
    private static readonly string Fixtures = Path.Combine(SourceTree.Root, "tests", "fixtures", "workflow-viewer");

    // Pieces rendered with a mark per kind: <type>, {state}, @role.
    private const string Render = """
        globalThis.render = ps => ps.map(p => 'text' in p ? p.text : 'type' in p ? '<' + p.type + '>' : 'state' in p ? '{' + p.state + '}' : '@' + p.role).join('');
        """;

    private static JsHost Host()
    {
        var host = new JsHost("export-model.js", "viewer-graph.js", "viewer-detail.js", "viewer-words.js", "viewer-guide.js");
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

    private static string Move(string trigger, string? to = null, string roles = "r1", bool claim = false, string guards = "", string binds = "", string files = "", bool returns = false, string? description = null)
    {
        static string List(string csv) => string.Join(",", csv.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(JsHost.Literal));
        var move = new JsonObject
        {
            ["trigger"] = trigger,
            ["returns"] = returns,
            ["roles"] = JsonNode.Parse($"[{List(roles)}]"),
            ["binds"] = JsonNode.Parse($"[{List(binds)}]"),
            ["files"] = JsonNode.Parse($"[{List(files)}]"),
            ["calls"] = JsonNode.Parse($$"""{"guards":[{{guards}}],"do":[{{(claim ? """{"name":"lease-take"}""" : "")}}]}"""),
        };
        if (to is not null) move["to"] = to;
        if (description is not null) move["description"] = description;
        return move.ToJsonString();
    }

    private static string State(string name, params string[] moves) =>
        $$"""{"name":{{JsHost.Literal(name)}},"terminal":false,"moves":[{{string.Join(",", moves)}}]}""";

    private static string End(string name) => $$"""{"name":{{JsHost.Literal(name)}},"terminal":true,"moves":[]}""";

    private static string Type(string name, params string[] states) =>
        $$"""{"name":{{JsHost.Literal(name)}},"initial":"a","states":[{{string.Join(",", states)}}]}""";

    private static string Workflow(params string[] types) => $$"""{"id":"w","roles":["r1","r2","r3"],"types":[{{string.Join(",", types)}}]}""";

    private static string Explain(JsHost host, string args)
    {
        var result = host.Eval($"(r => r === null ? null : {{ s: render(r.pieces), g: r.generated }})(AwGuide.explanation(wf, {args}))");
        return result.GetRawText();
    }

    private static string Explained(string sentence, bool generated) =>
        $$"""{"s":{{JsonSerializer.Serialize(sentence)}},"g":{{(generated ? "true" : "false")}}}""";

    private static void ShouldExplain(JsHost host, string args, string sentence, bool generated = true)
    {
        var result = JsonNode.Parse(Explain(host, args));

        result!["s"]!.GetValue<string>().ShouldBe(sentence);
        result["g"]!.GetValue<bool>().ShouldBe(generated);
    }

    // GD-1
    [Fact]
    public void An_authored_explanation_is_shown_as_written()
    {
        var move = Move("go", "b", description: "Move text.");
        var state = $$"""{"name":"a","terminal":false,"description":"State text.","moves":[{{move}}]}""";
        var host = Host(Workflow($$"""{"name":"t","initial":"a","description":"Type text.","states":[{{state}}]}"""));

        Explain(host, "'t'").ShouldBe(Explained("Type text.", false));
        Explain(host, "'t', 'a'").ShouldBe(Explained("State text.", false));
        Explain(host, "'t', 'a', 0").ShouldBe(Explained("Move text.", false));
        host.Eval("AwGuide.explanation(wf, 't', 'a', 0).pieces").GetRawText().ShouldBe("""[{"text":"Move text."}]""");
    }

    // GD-2
    [Fact]
    public void A_missing_explanation_is_composed_from_the_structure()
    {
        var host = Host(Workflow(Type("t",
            State("a", Move("claim", roles: "r1", claim: true), Move("go", "definition-review", "r2"), Move("drop", "cancelled", "r1,r2,r3")),
            State("definition-review", Move("finish", "done", "r1,r2,r3")),
            End("done"), End("cancelled"))));

        ShouldExplain(host, "'t', 'a'", "Worked by @r1. Moves lead to {definition-review} or {cancelled}.");
        ShouldExplain(host, "'t', 'done'", "An end state: items here are finished.");
        ShouldExplain(host, "'t', 'definition-review', 0", "Any role moves the item to {done}.");
    }

    // AC19: the any-role and holder rules of a generated move sentence, which GD-2 shows only for the first.
    [Fact]
    public void A_generated_move_sentence_says_who_may_make_it()
    {
        const string holder = """{"name":"lease-claimed-by"}""";
        var host = Host(Workflow(Type("t",
            State("a",
                Move("one", "b", "r1"),
                Move("two", "b", "r1,r2"),
                Move("held", "b", "r1,r2", guards: holder),
                Move("auto", "b", "system"),
                Move("note"),
                Move("back", returns: true),
                Move("same", "a", "r2")),
            State("b"))));

        ShouldExplain(host, "'t', 'a', 0", "@r1 moves the item to {b}.");
        ShouldExplain(host, "'t', 'a', 1", "@r1 or @r2 moves the item to {b}.");
        ShouldExplain(host, "'t', 'a', 2", "Whoever holds the item moves the item to {b}.");
        ShouldExplain(host, "'t', 'a', 3", "The system moves the item to {b}.");
        ShouldExplain(host, "'t', 'a', 4", "@r1 keeps the item in its state.");
        ShouldExplain(host, "'t', 'a', 5", "@r1 returns the item to the state it came from.");
        ShouldExplain(host, "'t', 'a', 6", "@r2 keeps the item in its state.");
    }

    // GD-3
    [Fact]
    public void A_type_without_a_description_has_no_explanation()
    {
        var host = Host(Workflow(Type("t", State("a"))));

        host.Eval("AwGuide.explanation(wf, 't')").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    // GD-4
    [Fact]
    public void A_state_with_nothing_to_report_still_gets_a_sentence()
    {
        var host = Host(Workflow(Type("t", State("a"), State("b", Move("note")), State("c", Move("back", returns: true)))));

        ShouldExplain(host, "'t', 'a'", "No role claims items here and no move leads to another state.");
        ShouldExplain(host, "'t', 'b'", "No role claims items here and no move leads to another state.");
        ShouldExplain(host, "'t', 'c'", "A move returns the item to the state it came from.");
    }

    // GD-5
    [Fact]
    public void A_state_is_worked_by_the_roles_of_its_claim_moves()
    {
        var host = Host(Workflow(Type("t",
            State("a", Move("x", roles: "r1", claim: true), Move("y", roles: "r1", claim: true), Move("z", roles: "r2,system", claim: true), Move("n", roles: "r3")),
            State("b", Move("n", roles: "r3")))));

        host.Eval("AwGuide.workedBy(wf, 't', 'a')").GetRawText().ShouldBe("""["r1","r2"]""");
        host.Eval("AwGuide.workedBy(wf, 't', 'b')").GetRawText().ShouldBe("[]");
    }

    private static string Order(JsHost host, string type, string state)
    {
        var triggers = $"(s => (o => ({{ own: o.own.map(i => s.moves[i].trigger), universal: o.universal.map(i => s.moves[i].trigger) }}))(AwGuide.order(wf, '{type}', '{state}')))";
        return host.Eval($"{triggers}(wf.types.find(t => t.name === '{type}').states.find(s => s.name === '{state}'))").GetRawText();
    }

    // GD-6: the moves are declared in another order than the one they are read in.
    [Fact]
    public void Moves_are_ordered_claim_main_forward_other_changes_then_stays()
    {
        var release = Move("release");
        var cancel = Move("cancelled", "cancelled");
        var host = Host(Workflow(Type("t",
            State("a", release, cancel, Move("start", "in-review")),
            State("in-progress", release, cancel, Move("submit", "in-review")),
            State("in-review",
                release,
                Move("note"),
                Move("changes-requested", "in-progress"),
                Move("escalated", "awaiting-decision"),
                cancel,
                Move("approved", "done"),
                Move("claim", claim: true)),
            State("awaiting-decision", release, cancel),
            End("done"), End("cancelled"))));

        Order(host, "t", "in-review").ShouldBe("""{"own":["claim","approved","changes-requested","escalated","note"],"universal":["cancelled","release"]}""");
    }

    // GD-6
    [Fact]
    public void The_main_forward_move_is_exactly_one()
    {
        var host = Host(Workflow(
            Type("twice",
                State("a", Move("note"), Move("self", "a"), Move("side", "c"), Move("go", "b"), Move("again", "b")),
                State("b", Move("finish", "done")),
                State("c"),
                End("done")),
            Type("off",
                State("a", Move("go", "b"), Move("side", "c")),
                State("b", Move("finish", "done")),
                State("c", Move("undo", "a"), Move("x", "d"), Move("y", "e")),
                State("d"), State("e"), End("done")),
            Type("ends",
                State("a", Move("go", "b")),
                State("b", Move("undo", "a"), Move("drop", "out"), Move("first", "c"), Move("second", "d")),
                State("c", Move("on", "done")),
                State("d", Move("on", "done")),
                End("done"), End("out"))));

        Order(host, "twice", "a").ShouldBe("""{"own":["go","side","again","note","self"],"universal":[]}""");
        Order(host, "off", "c").ShouldBe("""{"own":["x","undo","y"],"universal":[]}""");
        Order(host, "ends", "b").ShouldBe("""{"own":["first","undo","drop","second"],"universal":[]}""");
    }

    private const string Reachable = """
        (kind, mine, other, name) => wf.types.map(t => t.name).map(type => ({ type, moves: AwGraph.lines(wf)
          .filter(l => l.kind === kind && l[mine] === name && l[other] === type)
          .map(l => ({ type: l.type, state: l.state, trigger: l.trigger })) }))
          .filter(e => e.moves.length > 0)
        """;

    // GD-7
    [Fact]
    public void Relations_list_what_each_type_does_to_others_and_has_done_to_it()
    {
        var host = Exported(Path.Combine(SourceTree.Root, "samples", "agentworkflow.workflow.yaml"));
        var types = host.Eval("wf.types.map(t => t.name)").EnumerateArray().Select(e => e.GetString()!).ToList();

        var all = host.Eval("AwGuide.relations(wf, null)");
        var story = host.Eval("AwGuide.relations(wf, 'story')");

        all.EnumerateArray().Select(e => e.GetProperty("type").GetString()).ShouldBe(types);
        foreach (var entry in all.EnumerateArray())
        {
            var type = entry.GetProperty("type").GetString()!;
            var created = host.Eval($"wf.types.map(t => t.name).filter(n => AwGraph.lines(wf).some(l => l.kind === 'creates' && l.type === '{type}' && l.toType === n))");
            entry.GetProperty("creates").GetRawText().ShouldBe(created.GetRawText(), type);
        }

        story.EnumerateObject().Select(p => p.Name).ShouldBe(["creates", "runs", "checks", "createdBy", "runBy", "checkedBy"]);
        foreach (var (key, kind, mine, other) in new[]
        {
            ("creates", "creates", "type", "toType"), ("runs", "runs", "type", "toType"), ("checks", "checks", "type", "toType"),
            ("createdBy", "creates", "toType", "type"), ("runBy", "runs", "toType", "type"), ("checkedBy", "checks", "toType", "type"),
        })
        {
            var expected = host.Eval($"({Reachable})('{kind}', '{mine}', '{other}', 'story')");
            var distinct = expected.EnumerateArray()
                .Select(e => (e.GetProperty("type").GetString(), string.Join(";", e.GetProperty("moves").EnumerateArray().Select(m => m.GetRawText()).Distinct())));
            var actual = story.GetProperty(key).EnumerateArray()
                .Select(e => (e.GetProperty("type").GetString(), string.Join(";", e.GetProperty("moves").EnumerateArray().Select(m => m.GetRawText()))));
            actual.ShouldBe(distinct, key);
        }

        story.GetProperty("creates").GetArrayLength().ShouldBeGreaterThan(0);
        story.GetProperty("checks").GetArrayLength().ShouldBeGreaterThan(0);
    }

    // GD-7
    [Fact]
    public void A_type_that_creates_itself_is_listed_once_each_way()
    {
        var host = Host(Workflow(
            Type("t", State("a", Move("split", files: "t,u"), Move("again", files: "t"))),
            Type("u", State("a"))));
        const string moves = """[{"type":"t","state":"a","trigger":"split"},{"type":"t","state":"a","trigger":"again"}]""";
        const string split = """[{"type":"t","state":"a","trigger":"split"}]""";

        var t = host.Eval("AwGuide.relations(wf, 't')");

        t.GetProperty("creates").GetRawText().ShouldBe($$"""[{"type":"t","moves":{{moves}}},{"type":"u","moves":{{split}}}]""");
        t.GetProperty("createdBy").GetRawText().ShouldBe($$"""[{"type":"t","moves":{{moves}}}]""");
        host.Eval("AwGuide.relations(wf, null)").GetRawText().ShouldBe("""[{"type":"t","creates":["t","u"]},{"type":"u","creates":[]}]""");
    }

    // GD-7: two effects of one move lead to two states, so the diagram has two lines; the move is still listed once.
    [Fact]
    public void A_move_behind_several_lines_to_one_type_is_listed_once()
    {
        const string go = """{"name":"emit-effect","inputs":{"types":["u"],"fire":"go"}}""";
        const string stop = """{"name":"emit-effect","inputs":{"types":["u"],"fire":"stop"}}""";
        var fan = $$$"""{"trigger":"fan","returns":false,"roles":["r1"],"binds":[],"files":[],"calls":{"guards":[],"do":[{{{go}}},{{{stop}}}]}}""";
        var host = Host(Workflow(Type("t", State("a", fan)), Type("u", State("a", Move("go", "b"), Move("stop", "c")), State("b"), State("c"))));

        host.Eval("AwGraph.lines(wf).filter(l => l.kind === 'runs').length").GetInt32().ShouldBe(2);
        host.Eval("AwGuide.relations(wf, 't').runs").GetRawText().ShouldBe("""[{"type":"u","moves":[{"type":"t","state":"a","trigger":"fan"}]}]""");
    }

    // GD-8
    [Fact]
    public void A_state_says_what_it_does_to_other_types_unless_that_line_kind_is_hidden()
    {
        const string check = """{"name":"children-all-in","inputs":{"types":["task"],"states":["a"]}}""";
        const string run = """{"name":"emit-effect","inputs":{"target":"children","types":["task","bug"],"fire":"go"}}""";
        var fan = $$$"""{"trigger":"fan","returns":false,"roles":["r1"],"binds":[],"files":[],"calls":{"guards":[],"do":[{{{run}}}]}}""";
        var host = Host(Workflow(
            Type("story", State("a", Move("file", files: "task"), Move("close", guards: check), fan), State("b")),
            Type("task", State("a")),
            Type("bug", State("a"))));
        string Links(string state, string hidden) =>
            host.Eval($"AwGuide.stateLinks(wf, 'story', '{state}', {hidden}).map(l => [l.kind, render(l.pieces)])").GetRawText();
        const string creates = """["creates","Creates <task>"]""";
        const string runs = """["runs","Runs moves on <task> and <bug>"]""";
        const string checks = """["checks","Checks <task>"]""";

        Links("a", "[]").ShouldBe($"[{creates},{runs},{checks}]");
        Links("a", "['creates']").ShouldBe($"[{runs},{checks}]");
        Links("a", "new Set(['runs', 'checks'])").ShouldBe($"[{creates}]");
        Links("b", "[]").ShouldBe("[]");
        host.Eval("AwGuide.stateLinks(wf, 'story', 'a', [])[0].pieces").GetRawText().ShouldBe("""[{"text":"Creates "},{"type":"task"}]""");
    }

    // GD-9
    [Fact]
    public void A_closed_card_marks_the_end_or_the_edited_parts()
    {
        var host = Host(Workflow(Type("t",
            State("a",
                Move("finish", "done", binds: "title"),
                Move("edit", binds: "title,notes,title"),
                Move("go", "b", binds: "title"),
                Move("again", "a", binds: "notes"),
                Move("back", binds: "notes", returns: true)),
            State("b"), End("done"))));
        string Mark(int index) => host.Eval($"AwGuide.closedMark(wf, 't', 'a', {index})").GetRawText();

        Mark(0).ShouldBe("""{"end":true,"edits":[]}""");
        Mark(1).ShouldBe("""{"end":false,"edits":["title","notes"]}""");
        Mark(2).ShouldBe("""{"end":false,"edits":[]}""");
        Mark(3).ShouldBe("""{"end":false,"edits":["notes"]}""");
        Mark(4).ShouldBe("""{"end":false,"edits":[]}""");
    }

    // GD-10
    [Fact]
    public void The_key_has_one_entry_for_every_symbol_the_diagram_uses()
    {
        var host = Exported(Path.Combine(SourceTree.Root, "samples", "agentworkflow.workflow.yaml"));
        var kinds = host.Eval("[...new Set(AwGraph.lines(wf).map(l => l.kind))]").EnumerateArray().Select(e => e.GetString()!).ToList();
        var shapes = host.Eval("(roles => roles.map(r => AwGraph.roleStyle({ roles }, r).shape))(Array.from({ length: 40 }, (_, i) => 'r' + i))")
            .EnumerateArray().Select(e => e.GetString()!).Distinct().ToList();

        var symbols = host.Eval("AwGuide.SYMBOLS").EnumerateArray().ToList();

        symbols.Select(s => s.GetProperty("symbol").GetString()).ShouldBe([.. kinds, .. shapes, "end", "system", "selection", "inherited"], ignoreOrder: true);
        symbols.ShouldAllBe(s => !string.IsNullOrWhiteSpace(s.GetProperty("meaning").GetString()));
    }

    // Every AwGuide result over every type, state and move, as one JSON document.
    private const string Everything = """
        ({
          symbols: AwGuide.SYMBOLS,
          relations: AwGuide.relations(wf, null),
          types: wf.types.map(t => ({
            explanation: AwGuide.explanation(wf, t.name),
            relations: AwGuide.relations(wf, t.name),
            states: t.states.map(s => ({
              explanation: AwGuide.explanation(wf, t.name, s.name),
              workedBy: AwGuide.workedBy(wf, t.name, s.name),
              order: AwGuide.order(wf, t.name, s.name),
              links: AwGuide.stateLinks(wf, t.name, s.name, []),
              moves: s.moves.map((m, i) => ({ explanation: AwGuide.explanation(wf, t.name, s.name, i), mark: AwGuide.closedMark(wf, t.name, s.name, i) })),
            })),
          })),
        })
        """;

    private static readonly (string From, string To)[] Renames =
    [
        ("zork", "quux"), ("Zork", "Quux"), ("blip", "flop"), ("alpha", "gamma"), ("beta", "delta"), ("omega", "sigma"),
        ("gnome", "elf"), ("troll", "orc"), ("zap", "pow"), ("zip", "wham"),
    ];

    private static string Renamed(string text) => Renames.Aggregate(text, (t, r) => t.Replace(r.From, r.To, StringComparison.Ordinal));

    // Every engine-written or authored string: text pieces and key meanings.
    private static IEnumerable<string> Written(JsonNode? node) => node switch
    {
        JsonObject o => o.SelectMany(p => p.Key is "text" or "meaning" ? [p.Value!.GetValue<string>()] : Written(p.Value)),
        JsonArray a => a.SelectMany(Written),
        _ => [],
    };

    // GD-11
    [Fact]
    public void An_own_workflow_is_explained_from_its_export_alone()
    {
        var zork = File.ReadAllText(Path.Combine(Fixtures, "guide-zork.json"));

        var first = Host(zork).Eval(Everything).GetRawText();
        var second = Host(Renamed(zork)).Eval(Everything).GetRawText();

        second.ShouldBe(Renamed(first));
        var written = Written(JsonNode.Parse(first)).ToList();
        var names = "zork|blip|alpha|beta|omega|gnome|troll";
        var probe = "story|spike|analyst|architect|qa|dev|backlog|architected|in-review|test-planned";
        written.Where(t => Regex.IsMatch(t, $@"(?<![\w-])({names})(?![\w-])")).ShouldBeEmpty();
        written.Where(t => Regex.IsMatch(t, $@"(?<![\w-])({probe})(?![\w-])", RegexOptions.IgnoreCase)).ShouldBeEmpty();
        written.Count.ShouldBeGreaterThan(20);
    }
}
