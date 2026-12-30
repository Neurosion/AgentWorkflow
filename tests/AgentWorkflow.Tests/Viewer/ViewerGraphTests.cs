using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// viewer/viewer-graph.js run in Jint, with the vendored ELK for the layout cases.
// Fixtures hold the normalized workflow (`AwExport.parse(...).workflow` plus the `calls` and `reads` keys the graph reads).
public sealed class ViewerGraphTests
{
    private static readonly string Fixtures = Path.Combine(SourceTree.Root, "tests", "fixtures", "workflow-viewer");

    private static readonly string[] AllTypes = ["story", "spike", "task", "finding", "code-review", "security-review", "decision", "flag", "improvements", "improvement"];

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(Fixtures, name));

    private static JsHost Host(string workflowJson, bool elk = false)
    {
        var scripts = elk ? new[] { "vendor/elk.bundled.js", "export-model.js", "viewer-graph.js" } : ["export-model.js", "viewer-graph.js"];
        var host = new JsHost(scripts);
        host.Run($"globalThis.wf = JSON.parse({JsHost.Literal(workflowJson)});");
        return host;
    }

    private static string Mv(string trigger, string? to = null, bool returns = false) =>
        $$$"""{"trigger":{{{JsHost.Literal(trigger)}}}{{{(to is null ? "" : $",\"to\":{JsHost.Literal(to)}")}}},"returns":{{{(returns ? "true" : "false")}}},"roles":["r1"],"binds":[],"files":[],"reads":[],"calls":{"guards":[],"do":[]}}""";

    private static string St(string name, bool terminal, params string[] moves) =>
        $$"""{"name":{{JsHost.Literal(name)}},"terminal":{{(terminal ? "true" : "false")}},"moves":[{{string.Join(",", moves)}}]}""";

    private static string Ty(string name, string initial, params string[] states) =>
        $$"""{"name":{{JsHost.Literal(name)}},"initial":{{JsHost.Literal(initial)}},"states":[{{string.Join(",", states)}}]}""";

    private static string Wf(params string[] types) => $$"""{"id":"w","roles":["r1","r2"],"types":[{{string.Join(",", types)}}]}""";

    private static string SetOf(params string[] items) => $"new Set([{string.Join(",", items.Select(JsHost.Literal))}])";

    private static string Layout(JsHost host, string opened, string hidden = "new Set()") =>
        host.EvalAsync($"AwGraph.layout(wf, {opened}, {hidden}, new ELK())").GetRawText();

    private static string[] Strings(JsonElement array) => [.. array.EnumerateArray().Select(e => e.GetString()!)];

    private static (double X, double Y, double W, double H) Box(JsonElement e) =>
        (e.GetProperty("x").GetDouble(), e.GetProperty("y").GetDouble(), e.GetProperty("width").GetDouble(), e.GetProperty("height").GetDouble());

    private static bool Overlap((double X, double Y, double W, double H) a, (double X, double Y, double W, double H) b) =>
        a.X < b.X + b.W && b.X < a.X + a.W && a.Y < b.Y + b.H && b.Y < a.Y + a.H;

    private static bool Inside((double X, double Y, double W, double H) inner, (double X, double Y, double W, double H) outer) =>
        inner.X >= outer.X && inner.Y >= outer.Y && inner.X + inner.W <= outer.X + outer.W && inner.Y + inner.H <= outer.Y + outer.H;

    private static void ShouldNotOverlap(IReadOnlyList<(double X, double Y, double W, double H)> boxes)
    {
        for (var i = 0; i < boxes.Count; i++)
        {
            for (var j = i + 1; j < boxes.Count; j++) Overlap(boxes[i], boxes[j]).ShouldBeFalse($"boxes {i} and {j} overlap");
        }
    }

    private static JsonElement Dogfood() => JsonDocument.Parse(Fixture("graph-dogfood.json")).RootElement;

    private static void ShouldBeSound(JsonElement drawing, IReadOnlySet<string> opened, JsonElement workflow)
    {
        var regions = drawing.GetProperty("regions").EnumerateArray().ToList();
        regions.Select(r => r.GetProperty("type").GetString()).ShouldBe(workflow.GetProperty("types").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        ShouldNotOverlap([.. regions.Select(Box)]);
        var nodes = drawing.GetProperty("nodes").EnumerateArray().ToList();
        ShouldNotOverlap([.. nodes.Select(Box)]);
        foreach (var node in nodes)
        {
            var region = regions.Single(r => r.GetProperty("type").GetString() == node.GetProperty("type").GetString());
            Inside(Box(node), Box(region)).ShouldBeTrue($"{node.GetProperty("type")}/{node.GetProperty("state")} lies inside its region");
        }

        var expected = workflow.GetProperty("types").EnumerateArray().Where(t => opened.Contains(t.GetProperty("name").GetString()!))
            .SelectMany(t => t.GetProperty("states").EnumerateArray().Select(s => $"{t.GetProperty("name").GetString()}/{s.GetProperty("name").GetString()}"));
        nodes.Select(n => $"{n.GetProperty("type").GetString()}/{n.GetProperty("state").GetString()}").ShouldBe(expected, ignoreOrder: true);
        regions.Where(r => r.GetProperty("open").GetBoolean()).Select(r => r.GetProperty("type").GetString()).ShouldBe(workflow.GetProperty("types").EnumerateArray().Select(t => t.GetProperty("name").GetString()).Where(n => opened.Contains(n!)), ignoreOrder: true);
    }

    // G1
    [Fact]
    public void Every_type_is_laid_out_on_one_map_without_overlapping_boxes()
    {
        var host = Host(Fixture("graph-dogfood.json"), elk: true);

        var drawing = JsonDocument.Parse(Layout(host, SetOf(AllTypes))).RootElement;

        ShouldBeSound(drawing, AllTypes.ToHashSet(), Dogfood());
        drawing.GetProperty("width").GetDouble().ShouldBeGreaterThan(0);
        drawing.GetProperty("height").GetDouble().ShouldBeGreaterThan(0);
        var lines = drawing.GetProperty("lines").EnumerateArray().ToList();
        lines.ShouldNotBeEmpty();
        lines.ShouldAllBe(l => l.GetProperty("points").GetArrayLength() >= 2 && l.GetProperty("path").GetString()!.StartsWith('M'));
    }

    // G2
    [Fact]
    public void Opening_and_closing_types_lays_the_map_out_again_the_same_way_every_time()
    {
        var host = Host(Fixture("graph-dogfood.json"), elk: true);

        foreach (var opened in new string[][] { [], ["story"], ["story", "task"], AllTypes })
        {
            var first = Layout(host, SetOf(opened));
            var second = Layout(host, SetOf(opened));

            second.ShouldBe(first);
            ShouldBeSound(JsonDocument.Parse(first).RootElement, opened.ToHashSet(), Dogfood());
        }
    }

    // G3
    [Fact]
    public void A_hidden_line_kind_leaves_the_other_kinds_unchanged()
    {
        var host = Host(Fixture("graph-dogfood.json"), elk: true);

        var all = JsonDocument.Parse(Layout(host, SetOf(), SetOf())).RootElement.GetProperty("lines").EnumerateArray()
            .Select(l => (Kind: l.GetProperty("kind").GetString()!, Index: l.GetProperty("index").GetInt32())).ToList();
        var without = JsonDocument.Parse(Layout(host, SetOf(), SetOf("creates"))).RootElement.GetProperty("lines").EnumerateArray()
            .Select(l => (Kind: l.GetProperty("kind").GetString()!, Index: l.GetProperty("index").GetInt32())).ToList();

        all.Select(l => l.Kind).Distinct().Order().ShouldBe(["checks", "creates", "runs"]);
        without.ShouldBe(all.Where(l => l.Kind != "creates"));
    }

    // G4
    [Fact]
    public void Zoom_steps_by_a_fixed_factor_and_stops_at_the_limits()
    {
        var host = Host(Wf(Ty("t", "a", St("a", false))));

        host.Eval("AwGraph.zoomStep(1, 1)").GetDouble().ShouldBe(1.2, 1e-9);
        host.Eval("AwGraph.zoomStep(1, -1)").GetDouble().ShouldBe(1 / 1.2, 1e-9);
        host.Eval("(() => { let z = 1; for (let i = 0; i < 20; i++) z = AwGraph.zoomStep(z, 1); return z; })()").GetDouble().ShouldBe(2);
        host.Eval("(() => { let z = 1; for (let i = 0; i < 40; i++) z = AwGraph.zoomStep(z, -1); return z; })()").GetDouble().ShouldBe(0.08);
        host.Eval("AwGraph.zoomStep(2, 1)").GetDouble().ShouldBe(2);
        host.Eval("AwGraph.zoomStep(0.08, -1)").GetDouble().ShouldBe(0.08);
    }

    // G5
    [Fact]
    public void Lines_between_types_carry_their_kind_source_and_target()
    {
        var host = Host(Fixture("graph-rules.json"));

        var lines = host.Eval("AwGraph.lines(wf)");

        JsonNode.DeepEquals(JsonNode.Parse(lines.GetRawText()), JsonNode.Parse("""
            [
             {"kind":"creates","type":"parent","state":"p1","trigger":"file","move":0,"toType":"child","toState":"c1"},
             {"kind":"creates","type":"parent","state":null,"trigger":"abort","move":1,"toType":"child","toState":"c1"},
             {"kind":"runs","type":"parent","state":"p2","trigger":"start","move":0,"toType":"child","toState":"c2","fire":"go"},
             {"kind":"runs","type":"parent","state":"p2","trigger":"fan","move":1,"toType":"child","toState":"c2","fire":"go"},
             {"kind":"checks","type":"parent","state":"p3","trigger":"finish-all","move":0,"toType":"child"},
             {"kind":"checks","type":"parent","state":"p3","trigger":"finish-any","move":1,"toType":"child"},
             {"kind":"checks","type":"parent","state":"p3","trigger":"finish-none","move":2,"toType":"child"},
             {"kind":"checks","type":"child","state":"c1","trigger":"go","move":0,"toType":"parent"},
             {"kind":"runs","type":"child","state":"c1","trigger":"up","move":1,"toType":"parent","toState":"p4","fire":"finish"}
            ]
            """)).ShouldBeTrue(lines.GetRawText());
    }

    private static string Universal(JsHost host, string type) => host.Eval($"AwGraph.analyze(wf.types.find(t => t.name === '{type}')).universal.map(u => u.trigger).join(',')").GetString()!;

    // G6
    [Fact]
    public void A_move_is_universal_only_at_three_quarters_of_two_or_more_open_states()
    {
        string Open(int n, int[] withMove) => Ty("t", "o0", [
            .. Enumerable.Range(0, n).Select(i => withMove.Contains(i)
                ? St($"o{i}", false, Mv("step", $"o{(i + 1) % n}"), Mv("x", "end"))
                : St($"o{i}", false, Mv("step", $"o{(i + 1) % n}"))),
            St("end", true)]);

        Universal(Host(Wf(Open(4, [0, 1, 2]))), "t").ShouldBe("x");
        Universal(Host(Wf(Open(4, [0, 1]))), "t").ShouldBeEmpty();
        Universal(Host(Wf(Ty("t", "o0", St("o0", false, Mv("x", "end")), St("end", true)))), "t").ShouldBeEmpty();
        Universal(Host(Wf(Ty("t", "o0", St("o0", false, Mv("x", "o1")), St("o1", false, Mv("x", "o0")), St("o2", false, Mv("x", "o0"))))), "t").ShouldBeEmpty();
        var parked = Ty("t", "o0",
            St("o0", false, Mv("x", "end")), St("o1", false, Mv("x", "end")), St("o2", false, Mv("x", "end")),
            St("p1", false, Mv("back", "o0", returns: true)), St("p2", false, Mv("back", "o0", returns: true)), St("end", true));
        Universal(Host(Wf(parked)), "t").ShouldBe("x");
    }

    // G7
    [Fact]
    public void Each_move_gets_the_first_matching_kind()
    {
        var host = Host(Wf(Ty("t", "s1",
            St("s1", false, Mv("go", "s2"), Mv("stay1"), Mv("self", "s1"), Mv("cancel", "e")),
            St("s2", false, Mv("done", "s3"), Mv("back", "s1"), Mv("wait", "s2", returns: true), Mv("detour", "side")),
            St("side", false, Mv("return", "s2")),
            St("s3", true),
            St("e", true))));

        var kinds = host.Eval("Object.fromEntries(AwGraph.analyze(wf.types[0]).kinds)");

        kinds.GetProperty("s1").EnumerateArray().Select(k => k.GetString()).ShouldBe(["forward", "stay", "stay", "ending"]);
        kinds.GetProperty("s2").EnumerateArray().Select(k => k.GetString()).ShouldBe(["forward", "send back", "pause", "forward"]);
        kinds.GetProperty("side").EnumerateArray().Select(k => k.GetString()).ShouldBe(["send back"]);
        Strings(host.Eval("AwGraph.analyze(wf.types[0]).mainPath")).ShouldBe(["s1", "s2", "s3"]);
    }

    // G8
    [Fact]
    public void The_main_path_starts_at_the_initial_state_and_prefers_a_terminal_end()
    {
        var host = Host(Fixture("graph-dogfood.json"));
        var path = Strings(host.Eval("AwGraph.analyze(wf.types.find(t => t.name === 'story')).mainPath"));
        var story = Dogfood().GetProperty("types").EnumerateArray().Single(t => t.GetProperty("name").GetString() == "story");
        path[0].ShouldBe(story.GetProperty("initial").GetString());
        story.GetProperty("states").EnumerateArray().Single(s => s.GetProperty("name").GetString() == path[^1]).GetProperty("terminal").GetBoolean().ShouldBeTrue();
        path.Distinct().Count().ShouldBe(path.Length);

        string Path(params string[] states) => Strings(Host(Wf(Ty("t", "i", states))).Eval("AwGraph.analyze(wf.types[0]).mainPath")).Aggregate((a, b) => a + ">" + b);
        Path(St("i", false, Mv("x", "a"), Mv("y", "b")), St("a", false, Mv("z", "t")), St("b", false, Mv("z", "t")), St("t", true)).ShouldBe("i>a>t");
        Path(St("i", false, Mv("x", "a"), Mv("y", "i")), St("a", false, Mv("z", "i")), St("t", true)).ShouldBe("i>a");
        Path(St("i", false, Mv("short", "t"), Mv("long", "x")), St("x", false, Mv("n", "y")), St("y", false), St("t", true)).ShouldBe("i>t");
    }

    // G9
    [Fact]
    public void Analysis_of_a_thousand_dense_states_stays_inside_the_step_cap()
    {
        const int Count = 1000;
        var states = Enumerable.Range(0, Count).Select(i => St($"s{i}", i == Count - 1,
            [Mv("a", $"s{(i + 1) % Count}"), Mv("b", $"s{(i + 2) % Count}"), Mv("c", $"s{(i + 7) % Count}"), Mv("d", $"s{(i * 3) % Count}"), Mv("e", $"s{(i + 40) % Count}")])).ToArray();
        var host = Host(Wf(Ty("t", "s0", states)));

        var clock = Stopwatch.StartNew();
        var path = Strings(host.Eval("AwGraph.analyze(wf.types[0]).mainPath"));
        clock.Stop();

        path.ShouldNotBeEmpty();
        path[0].ShouldBe("s0");
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    private static HashSet<string> LitStates(JsHost host, string selection) =>
        [.. Strings(host.Eval($"[...AwGraph.lit(wf, {selection}).states].sort()"))];

    // G10
    [Fact]
    public void A_selected_state_lights_itself_its_neighbours_and_the_lines_that_touch_it()
    {
        var host = Host(Fixture("graph-dogfood.json"));
        var story = Dogfood().GetProperty("types").EnumerateArray().Single(t => t.GetProperty("name").GetString() == "story").GetProperty("states").EnumerateArray().ToList();
        var lines = host.Eval("AwGraph.lines(wf)").EnumerateArray().ToList();
        string? Opt(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        bool Touches(JsonElement l) => (Opt(l, "type") == "story" && Opt(l, "state") == "backlog") || (Opt(l, "toType") == "story" && Opt(l, "toState") == "backlog");

        var expected = new HashSet<string> { "story/backlog" };
        foreach (var to in story.Single(s => s.GetProperty("name").GetString() == "backlog").GetProperty("moves").EnumerateArray().Where(m => m.TryGetProperty("to", out _)).Select(m => m.GetProperty("to").GetString()!)) expected.Add($"story/{to}");
        foreach (var s in story.Where(s => s.GetProperty("moves").EnumerateArray().Any(m => m.TryGetProperty("to", out var to) && to.GetString() == "backlog"))) expected.Add($"story/{s.GetProperty("name").GetString()}");
        foreach (var l in lines.Where(Touches))
        {
            if (Opt(l, "state") is { } from) expected.Add($"{Opt(l, "type")}/{from}");
            if (Opt(l, "toState") is { } to) expected.Add($"{Opt(l, "toType")}/{to}");
        }

        var lit = host.Eval("(() => { const l = AwGraph.lit(wf, { type: 'story', state: 'backlog', roles: [] }); return { states: [...l.states].sort(), lines: [...l.lines].sort((a, b) => a - b), active: l.active }; })()");

        lit.GetProperty("states").EnumerateArray().Select(s => s.GetString()).ShouldBe(expected.Order(StringComparer.Ordinal));
        lit.GetProperty("lines").EnumerateArray().Select(i => i.GetInt32()).ShouldBe(lines.Select((l, i) => (l, i)).Where(p => Touches(p.l)).Select(p => p.i));
        lit.GetProperty("active").GetBoolean().ShouldBeTrue();

        var rules = Host(Fixture("graph-rules.json"));
        var picked = rules.Eval("(() => { const l = AwGraph.lit(wf, { type: 'parent', state: 'p2', line: 3, roles: [] }); return { states: [...l.states].sort(), lines: [...l.lines] }; })()");
        picked.GetProperty("lines").EnumerateArray().Select(i => i.GetInt32()).ShouldBe([3]);
        picked.GetProperty("states").EnumerateArray().Select(s => s.GetString()).ShouldBe(["child/c2", "parent/p2"]);
    }

    // G11
    [Fact]
    public void Picked_roles_light_exactly_where_they_act()
    {
        var host = Host(Fixture("graph-rules.json"));

        LitStates(host, "{ type: 'parent', roles: ['r1'] }").ShouldBe(["parent/p1", "parent/p3", "child/c1"], ignoreOrder: true);
        LitStates(host, "{ type: 'parent', roles: ['r2'] }").ShouldBe(["parent/p2", "child/c1"], ignoreOrder: true);
        LitStates(host, "{ type: 'parent', roles: ['r1', 'r2'] }").ShouldBe(["parent/p1", "parent/p2", "parent/p3", "child/c1"], ignoreOrder: true);
        Strings(host.Eval("[...AwGraph.lit(wf, { type: 'parent', roles: ['r1'] }).moves].sort()"))
            .ShouldBe(["child/c1/1", "parent/p1/0", "parent/p3/0", "parent/p3/1", "parent/p3/2", "parent/p3/4"]);
        LitStates(host, "{ roles: [] }").ShouldBeEmpty();
        host.Eval("AwGraph.lit(wf, { roles: [] }).active").GetBoolean().ShouldBeFalse();
    }

    // G12
    [Fact]
    public void A_picked_part_lights_the_states_the_detail_module_names()
    {
        var host = Host(Fixture("graph-rules.json"));
        host.Run("globalThis.AwDetail = { partUsers: (w, part) => new Set(part === 'plan' ? ['parent/p1', 'child/c2'] : []) };");

        LitStates(host, "{ type: 'parent', state: 'p3', roles: ['r1'], part: 'plan' }").ShouldBe(["child/c2", "parent/p1"], ignoreOrder: true);
        LitStates(host, "{ roles: [], part: 'none' }").ShouldBeEmpty();
    }

    // G13
    [Fact]
    public void A_role_keeps_one_colour_index_and_shape_and_the_eleventh_wraps_to_the_first()
    {
        var roles = string.Join(",", Enumerable.Range(0, 11).Select(i => $"\"role{i}\""));
        var host = Host($$"""{"id":"w","roles":[{{roles}}],"types":[]}""");

        var styles = host.Eval("wf.roles.map(r => AwGraph.roleStyle(wf, r))").EnumerateArray().ToList();

        styles.Select(s => s.GetProperty("index").GetInt32()).ShouldBe([0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 0]);
        styles.Take(10).Select(s => s.GetProperty("shape").GetString()).Distinct().Count().ShouldBe(10);
        styles[10].GetRawText().ShouldBe(styles[0].GetRawText());
        host.Eval("JSON.stringify(AwGraph.roleStyle(wf, 'role3')) === JSON.stringify(AwGraph.roleStyle(wf, 'role3'))").GetBoolean().ShouldBeTrue();
    }

    // G14
    [Fact]
    public void The_right_arrow_target_is_the_next_state_on_the_main_path()
    {
        var host = Host(Fixture("graph-dogfood.json"));
        host.Eval("AwGraph.nextForward(wf, 'story', 'backlog')").GetString().ShouldBe("definition-review");

        var detour = Host(Wf(Ty("t", "s1",
            St("s1", false, Mv("detour", "side"), Mv("main", "s2")),
            St("s2", false, Mv("fin", "end")),
            St("side", false, Mv("back", "s1")),
            St("end", true))));

        detour.Eval("AwGraph.nextForward(wf, 't', 's1')").GetString().ShouldBe("s2");
        detour.Eval("AwGraph.nextForward(wf, 't', 'side')").ValueKind.ShouldBe(JsonValueKind.Null);
        detour.Eval("AwGraph.nextForward(wf, 't', 'end')").ValueKind.ShouldBe(JsonValueKind.Null);

        var offPath = Host(Wf(Ty("t", "s1",
            St("s1", false, Mv("a", "x"), Mv("b", "end")),
            St("x", false, Mv("c", "y")),
            St("y", false, Mv("d", "x")),
            St("end", true))));
        offPath.Eval("AwGraph.nextForward(wf, 't', 'x')").GetString().ShouldBe("y");
    }

    // G15
    [Fact]
    public void The_focus_box_holds_every_lit_node_and_the_line_ends_that_touch_them()
    {
        var host = Host(Fixture("graph-rules.json"), elk: true);
        var drawing = host.EvalAsync($"AwGraph.layout(wf, {SetOf("parent", "child")}, new Set(), new ELK())");
        host.Run($"globalThis.drawing = {drawing.GetRawText()};");

        var both = host.Eval("AwGraph.focusBox(drawing, new Set(['parent/p1', 'child/c1']))");
        var nodes = drawing.GetProperty("nodes").EnumerateArray().Where(n => n.GetProperty("state").GetString() is "p1" or "c1").Select(Box).ToList();
        foreach (var node in nodes) Inside(node, Box(both)).ShouldBeTrue();
        var lines = drawing.GetProperty("lines").EnumerateArray().Where(l => l.GetProperty("state").ValueKind == JsonValueKind.String && l.GetProperty("state").GetString() is "p1" or "c1").ToList();
        lines.ShouldNotBeEmpty();
        foreach (var line in lines)
        {
            var points = line.GetProperty("points").EnumerateArray().ToList();
            foreach (var end in new[] { points[0], points[^1] })
            {
                var (x, y) = (end.GetProperty("x").GetDouble(), end.GetProperty("y").GetDouble());
                Inside((x, y, 0, 0), Box(both)).ShouldBeTrue();
            }
        }

        // c2 and p4 are touched by lines ending on them, so pick a state no line touches.
        var single = host.Eval("AwGraph.focusBox(drawing, new Set(['parent/px']))");
        var px = drawing.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("state").GetString() == "px");
        var (nx, ny, nw, nh) = Box(px);
        Box(single).ShouldBe((nx - 24, ny - 24, nw + 48, nh + 48));

        var whole = host.Eval("AwGraph.focusBox(drawing, new Set())");
        Box(whole).ShouldBe((0, 0, drawing.GetProperty("width").GetDouble(), drawing.GetProperty("height").GetDouble()));
    }

    // G16
    [Fact]
    public void Rank_is_the_shortest_move_distance_and_unreachable_states_come_last()
    {
        var host = new JsHost("export-model.js", "viewer-graph.js");
        host.Run($"globalThis.wf = AwExport.parse({JsHost.Literal(Fixture("layout-ranks.json"))}, 'x.json').workflow;");

        var rank = host.Eval("Object.fromEntries(AwGraph.analyze(wf.types[0]).rank)");

        rank.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32()).ShouldBe(new Dictionary<string, int> { ["a"] = 0, ["b"] = 1, ["c"] = 2, ["d"] = 3 });
    }

    // GR-1: a runs line says which trigger it fires; a set-only effect fires none.
    [Fact]
    public void A_runs_line_carries_the_trigger_it_fires()
    {
        var host = new JsHost("export-model.js", "viewer-graph.js");
        var sample = Path.Combine(SourceTree.Root, "samples", "features", "15-effects.workflow.yaml");
        host.Run($"globalThis.wf = AwExport.parse({JsHost.Literal(AgentWorkflow.Tests.Flows.WorkflowExportTests.Export(sample))}, 'x.json').workflow;");

        var runs = host.Eval("AwGraph.lines(wf).filter(l => l.kind === 'runs').map(l => [l.type, l.trigger, l.toType, l.fire || '-'].join(' '))");

        Strings(runs).ShouldBe(["story cancelled task obsoleted", "story pruned task obsoleted", "story started task -"], ignoreOrder: true);
        host.Eval("AwGraph.lines(wf).filter(l => l.kind !== 'runs' && 'fire' in l).length").GetInt32().ShouldBe(0);
    }

    // G17
    [Fact]
    public void The_graph_module_names_no_sample_type_state_or_role()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sample in Directory.GetFiles(Path.Combine(SourceTree.Root, "samples"), "*.workflow.yaml"))
        {
            var export = JsonDocument.Parse(AgentWorkflow.Tests.Flows.WorkflowExportTests.Export(sample)).RootElement;
            foreach (var role in export.GetProperty("roles").EnumerateArray()) names.Add(role.GetString()!);
            foreach (var type in export.GetProperty("types").EnumerateArray())
            {
                names.Add(type.GetProperty("name").GetString()!);
                foreach (var state in type.GetProperty("states").EnumerateArray()) names.Add(state.GetProperty("name").GetString()!);
            }
        }

        var literals = new HashSet<string>(StringComparer.Ordinal);
        foreach (var script in new[] { "viewer-graph.js", "viewer-detail.js", "viewer-nav.js", "viewer-source.js", "viewer-words.js" }.Select(f => Path.Combine(SourceTree.Root, "viewer", f)).Where(File.Exists))
        {
            foreach (Match m in Regex.Matches(File.ReadAllText(script), """'([^'\\\n]*)'|"([^"\\\n]*)"|`([^`\\\n]*)`""")) literals.Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value);
        }

        literals.Intersect(names).ShouldBeEmpty();
    }

    private static string Act(string trigger, string? to, string roles, string binds = "") =>
        $$$"""{"trigger":{{{JsHost.Literal(trigger)}}}{{{(to is null ? "" : $",\"to\":{JsHost.Literal(to)}")}}},"returns":false,"roles":[{{{roles}}}],"binds":[{{{binds}}}],"files":[],"reads":[],"calls":{"guards":[],"do":[]}}""";

    private static string ActingWorkflow() => $$"""{"id":"w","roles":["ba","dev"],"types":[{{Ty("story", "backlog",
        St("backlog", false,
            Act("drafted", "defined", "\"ba\""),
            Act("tags-added", null, "\"ba\"", "\"tags\""),
            Act("release", null, "\"ba\",\"dev\""),
            Act("ask-note", null, "\"dev\"")),
        St("defined", false, Act("release", null, "\"ba\",\"dev\""), Act("finish", "done", "\"ba\"")),
        St("done", true))}}]}""";

    // C6
    [Fact]
    public void The_shared_rule_picks_the_moves_that_act()
    {
        var host = Host(ActingWorkflow());

        Strings(host.Eval("(() => { const t = wf.types[0]; return AwGraph.actingIn(AwGraph.analyze(t), t.states[0]).map(String); })()")).ShouldBe(["0", "1"]);
    }

    // C7
    [Fact]
    public void The_graph_lights_the_moves_the_shared_rule_picks()
    {
        var host = Host(ActingWorkflow());

        Strings(host.Eval("[...AwGraph.lit(wf, { roles: ['ba'] }).moves].filter(k => k.startsWith('story/backlog/')).sort()")).ShouldBe(["story/backlog/0", "story/backlog/1"]);
        Strings(host.Eval("[...AwGraph.lit(wf, { roles: ['dev'] }).moves].filter(k => k.startsWith('story/backlog/'))")).ShouldBeEmpty();
    }

    // C9
    [Fact]
    public void The_shared_rule_handles_edge_inputs()
    {
        string Acting(params string[] states) => string.Join(",", Host($$"""{"id":"w","roles":["r"],"types":[{{Ty("t", "a", states)}}]}""")
            .Eval("(() => { const t = wf.types[0]; return t.states.map(s => AwGraph.actingIn(AwGraph.analyze(t), s).join('+')).join('|'); })()").GetString()!);

        Acting(St("a", false)).ShouldBe("");
        Acting(St("a", false, Act("x", null, "\"r\"", ""))).ShouldBe("");
        Acting(St("a", false, Act("x", null, "\"r\"", "1,null"))).ShouldBe("");
        Acting(St("a", false, Act("x", "b", "\"r\""), Act("y", null, "\"r\"", "\"p\""))).ShouldBe("0+1");
        Acting(St("a", false, Act("x", "e", "\"r\"")), St("b", false, Act("x", "e", "\"r\"")), St("e", true)).ShouldBe("||");
    }

    // C10
    [Fact]
    public void The_graph_lights_exactly_the_shared_rule_on_every_sample()
    {
        var problems = new List<string>();
        foreach (var sample in Directory.GetFiles(Path.Combine(SourceTree.Root, "samples"), "*.workflow.yaml"))
        {
            var host = new JsHost("export-model.js", "viewer-graph.js");
            host.Run($"globalThis.wf = AwExport.parse({JsHost.Literal(AgentWorkflow.Tests.Flows.WorkflowExportTests.Export(sample))}, 'x.json').workflow;");
            var bad = host.Eval("""
                (() => {
                  const lit = AwGraph.lit(wf, { roles: wf.roles }).moves;
                  const out = [];
                  for (const t of wf.types) {
                    const analysis = AwGraph.analyze(t);
                    for (const s of t.states) {
                      const acting = AwGraph.actingIn(analysis, s).filter(i => s.moves[i].roles.some(r => wf.roles.includes(r))).map(String).join();
                      const lit2 = s.moves.map((m, i) => i).filter(i => lit.has(t.name + '/' + s.name + '/' + i)).map(String).join();
                      if (acting !== lit2) out.push(t.name + '/' + s.name);
                    }
                  }
                  return out;
                })()
                """);
            problems.AddRange(bad.EnumerateArray().Select(e => Path.GetFileName(sample) + ":" + e.GetString()));
        }

        problems.ShouldBeEmpty();
    }
}
