using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Flows;
using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// Move and wire labels are placed by the layout (viewer-graph.js) and drawn at one position on screen and in the image.
// Jint runs the vendored ELK, viewer-graph.js and viewer-map.js; the DOM and canvas are recording stubs.
public sealed class ViewerLabelTests
{
    private const double CharWidth = 6.6;
    private const double BoxHeight = 13.2;

    // Spacing between an edge and its label, as set in viewer-graph.js LAYOUT_OPTIONS.
    private const double EdgeLabelSpacing = 4;

    private static readonly string Samples = Path.Combine(SourceTree.Root, "samples");
    private static readonly string Fixtures = Path.Combine(SourceTree.Root, "tests", "fixtures", "workflow-viewer");

    private static string[] SampleFiles() => [.. Directory.GetFiles(Samples, "*.workflow.yaml").Order()];

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(Fixtures, name));

    private sealed record Label(string Text, string Full, double Cx, double Cy, double W, double H);

    private sealed record EdgeDump(string Type, string From, string To, (double X, double Y)[] Points, Label[] Labels);

    private sealed record LineDump(string Type, string ToType, string Kind, string Trigger, (double X, double Y)[] Points, Label Label);

    private sealed record Dump(EdgeDump[] Edges, LineDump[] Lines);

    private const string DumpScript = """
        globalThis.shape = (l) => { const c = AwGraph.labelAt(l); return { text: l.text, full: l.full, cx: c.x, cy: c.y, w: l.width, h: l.height }; };
        globalThis.pts = (ps) => ps.map((p) => [p.x, p.y]);
        globalThis.dump = (d) => ({
          edges: d.edges.map((e) => ({ type: e.type, from: e.from, to: e.to, points: pts(e.points), labels: e.labels.map(shape) })),
          lines: d.lines.map((l) => ({ type: l.type, toType: l.toType, kind: l.kind, trigger: l.trigger, points: pts(l.points), label: shape(l.label) })),
        });
        globalThis.everyType = () => new Set(wf.types.map((t) => t.name));
        """;

    private static JsHost GraphHost(string exportJson)
    {
        var host = new JsHost("vendor/elk.bundled.js", "export-model.js", "viewer-graph.js");
        host.Run(DumpScript);
        host.Run($"globalThis.wf = AwExport.parse({JsHost.Literal(exportJson)}, 'x.json').workflow;");
        return host;
    }

    // Shared by the cases that read every shipped sample. The Jint host is not thread-safe: the caches stay private to this class, whose cases run one at a time.
    private static readonly OnceCache<string, JsHost> Hosts = new(file => GraphHost(WorkflowExportTests.Export(file)));

    private static readonly OnceCache<(string File, string Opened), Dump> Layouts = new(key => Laid(Hosts.Get(key.File), key.Opened));

    // Cases only read the returned Dump; it is shared.
    private static Dump SampleLayout(string file, string opened = "everyType()")
    {
        var key = (Path.GetFullPath(file), opened);
        var dump = Layouts.Get(key);
        TestContext.Current.TestOutputHelper?.WriteLine($"layout {Path.GetFileName(file)} {opened}: computed {Layouts.Computed(key)}");
        return dump;
    }

    private static Label ReadLabel(JsonElement e) =>
        new(e.GetProperty("text").GetString()!, e.GetProperty("full").GetString()!, e.GetProperty("cx").GetDouble(), e.GetProperty("cy").GetDouble(), e.GetProperty("w").GetDouble(), e.GetProperty("h").GetDouble());

    private static (double, double)[] ReadPoints(JsonElement e) => [.. e.EnumerateArray().Select(p => (p[0].GetDouble(), p[1].GetDouble()))];

    private static Dump Laid(JsHost host, string opened = "everyType()")
    {
        var json = host.EvalAsync($"AwGraph.layout(wf, {opened}, new Set(), new ELK()).then(dump)");
        var edges = json.GetProperty("edges").EnumerateArray()
            .Select(e => new EdgeDump(e.GetProperty("type").GetString()!, e.GetProperty("from").GetString()!, e.GetProperty("to").GetString()!, ReadPoints(e.GetProperty("points")), [.. e.GetProperty("labels").EnumerateArray().Select(ReadLabel)]));
        var lines = json.GetProperty("lines").EnumerateArray()
            .Select(l => new LineDump(l.GetProperty("type").GetString()!, l.GetProperty("toType").GetString()!, l.GetProperty("kind").GetString()!, l.GetProperty("trigger").GetString()!, ReadPoints(l.GetProperty("points")), ReadLabel(l.GetProperty("label"))));
        return new Dump([.. edges], [.. lines]);
    }

    // Test-side box rule: centre from labelAt, width = shown chars x 6.6, height 13.2. Touching edges do not overlap.
    private static (double L, double T, double R, double B) BoxOf(string text, double cx, double cy) =>
        (cx - text.Length * CharWidth / 2, cy - BoxHeight / 2, cx + text.Length * CharWidth / 2, cy + BoxHeight / 2);

    private static bool Overlaps(string textA, double ax, double ay, string textB, double bx, double by)
    {
        var a = BoxOf(textA, ax, ay);
        var b = BoxOf(textB, bx, by);
        return a.L < b.R && b.L < a.R && a.T < b.B && b.T < a.B;
    }

    // Every colliding pair, one line each: "<sample file> | <scope> | state map|wire view | '<a>' overlaps '<b>'".
    private static List<string> Collisions(string file, string scope, string view, IReadOnlyList<Label> labels)
    {
        var found = new List<string>();
        for (var i = 0; i < labels.Count; i++)
        {
            for (var j = i + 1; j < labels.Count; j++)
            {
                if (Overlaps(labels[i].Text, labels[i].Cx, labels[i].Cy, labels[j].Text, labels[j].Cx, labels[j].Cy))
                {
                    found.Add($"{file} | {scope} | {view} | '{labels[i].Text}' overlaps '{labels[j].Text}'");
                }
            }
        }

        return found;
    }

    private static List<string> StateMapCollisions(string file, Dump dump) =>
        [.. dump.Edges.GroupBy(e => e.Type).SelectMany(g => Collisions(file, g.Key, "state map", [.. g.SelectMany(e => e.Labels)]))];

    // A group of lines shares one Label; groups are told apart by type pair and kind.
    private static List<(string Scope, LineDump Line)> WireGroups(Dump dump) =>
        [.. dump.Lines.GroupBy(l => (l.Type, l.ToType, l.Kind)).Select(g => ($"{g.Key.Type} -> {g.Key.ToType}", g.First()))];

    private static List<string> WireCollisions(string file, Dump dump)
    {
        var groups = WireGroups(dump);
        var found = new List<string>();
        for (var i = 0; i < groups.Count; i++)
        {
            for (var j = i + 1; j < groups.Count; j++)
            {
                var a = groups[i].Line.Label;
                var b = groups[j].Line.Label;
                if (Overlaps(a.Text, a.Cx, a.Cy, b.Text, b.Cx, b.Cy))
                {
                    found.Add($"{file} | {groups[i].Scope} / {groups[j].Scope} | wire view | '{a.Text}' overlaps '{b.Text}'");
                }
            }
        }

        return found;
    }

    private static double DistanceToRoute(Label label, (double X, double Y)[] points)
    {
        var box = BoxOf(label.Text, label.Cx, label.Cy);
        var best = double.MaxValue;
        for (var i = 0; i + 1 < points.Length; i++)
        {
            var (ax, ay) = points[i];
            var (bx, by) = points[i + 1];
            var steps = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(bx - ax), Math.Abs(by - ay)) * 2));
            for (var s = 0; s <= steps; s++)
            {
                var x = ax + (bx - ax) * s / steps;
                var y = ay + (by - ay) * s / steps;
                var dx = Math.Max(0, Math.Max(box.L - x, x - box.R));
                var dy = Math.Max(0, Math.Max(box.T - y, y - box.B));
                best = Math.Min(best, Math.Sqrt(dx * dx + dy * dy));
            }
        }

        return best;
    }

    private static List<string> OffRoute(string file, Dump dump)
    {
        var found = new List<string>();
        var limit = EdgeLabelSpacing + BoxHeight;
        foreach (var edge in dump.Edges)
        {
            foreach (var label in edge.Labels)
            {
                var distance = DistanceToRoute(label, edge.Points);
                if (distance > limit) found.Add($"{file} | {edge.Type} {edge.From} -> {edge.To} | '{label.Text}' is {distance:0.0} from its route");
            }
        }

        foreach (var (scope, line) in WireGroups(dump))
        {
            var distance = DistanceToRoute(line.Label, line.Points);
            if (distance > limit) found.Add($"{file} | {scope} | '{line.Label.Text}' is {distance:0.0} from its route");
        }

        return found;
    }

    private static EdgeDump EdgeOf(Dump dump, string type, string from, string to) =>
        dump.Edges.Single(e => e.Type == type && e.From == from && e.To == to);

    // TC1
    [Fact]
    public void Ready_to_in_review_and_back_carry_their_own_labels_that_do_not_overlap()
    {
        var host = GraphHost(WorkflowExportTests.Export(Path.Combine(Samples, "readme.workflow.yaml")));

        var dump = Laid(host, "new Set(['story'])");

        var submitted = EdgeOf(dump, "story", "ready", "in-review");
        var changes = EdgeOf(dump, "story", "in-review", "ready");
        submitted.Labels.Select(l => l.Text).ShouldBe(["submitted"]);
        submitted.Labels.Select(l => l.Full).ShouldBe(["submitted"]);
        changes.Labels.Select(l => l.Text).ShouldBe(["changes-requested"]);
        changes.Labels.Select(l => l.Full).ShouldBe(["changes-requested"]);
        Collisions("readme.workflow.yaml", "story", "state map", [submitted.Labels[0], changes.Labels[0]]).ShouldBeEmpty();
    }

    // TC2
    [Fact]
    public void No_two_move_labels_overlap_on_any_shipped_sample()
    {
        var files = SampleFiles();
        files.Length.ShouldBeGreaterThan(0);
        files.Select(Path.GetFileName).ShouldContain("readme.workflow.yaml");
        var found = new List<string>();
        foreach (var file in files)
        {
            var dump = SampleLayout(file);
            found.AddRange(StateMapCollisions(Path.GetFileName(file), dump));
        }

        found.ShouldBeEmpty();
    }

    // TC3
    [Fact]
    public void No_two_wire_labels_overlap_on_any_shipped_sample_and_a_group_counts_once()
    {
        var found = new List<string>();
        var labelled = 0;
        foreach (var file in SampleFiles())
        {
            foreach (var opened in new[] { "everyType()", "new Set()" })
            {
                var dump = SampleLayout(file, opened);
                labelled += dump.Lines.Length;
                foreach (var group in dump.Lines.GroupBy(l => (l.Type, l.ToType, l.Kind)))
                {
                    group.Select(l => l.Label).Distinct().Count().ShouldBe(1, $"{Path.GetFileName(file)} group {group.Key}");
                }

                found.AddRange(WireCollisions(Path.GetFileName(file), dump));
            }
        }

        labelled.ShouldBeGreaterThan(0);
        found.ShouldBeEmpty();
    }

    // TC4
    [Fact]
    public void Three_moves_on_one_pair_get_three_separate_labels()
    {
        var dump = Laid(GraphHost(Fixture("labels-three-moves.json")));

        EdgeOf(dump, "t", "A", "B").Labels.Select(l => l.Text).ShouldBe(["a1", "a2"]);
        EdgeOf(dump, "t", "B", "A").Labels.Select(l => l.Text).ShouldBe(["b1"]);
        Collisions("labels-three-moves.json", "t", "state map", [.. dump.Edges.SelectMany(e => e.Labels)]).ShouldBeEmpty();
        Directory.GetFiles(Samples, "labels-*").ShouldBeEmpty();
    }

    // TC5
    [Fact]
    public void The_overlap_check_fails_and_names_everything_on_both_views()
    {
        var a = new Label("alpha", "alpha", 50, 50, 33, 13.2);
        var b = new Label("beta", "beta", 50, 50, 26.4, 13.2);

        Collisions("x.workflow.yaml", "story", "state map", [a, b]).ShouldBe(["x.workflow.yaml | story | state map | 'alpha' overlaps 'beta'"]);

        var creates = new LineDump("story", "task", "creates", "alpha", [], a);
        var runs = new LineDump("story", "task", "runs", "beta", [], b);
        WireCollisions("x.workflow.yaml", new Dump([], [creates, runs])).ShouldBe(["x.workflow.yaml | story -> task / story -> task | wire view | 'alpha' overlaps 'beta'"]);
    }

    // TC6
    [Fact]
    public void The_overlap_check_treats_touching_boxes_as_apart_and_a_small_overlap_as_a_collision()
    {
        // two 5-char labels are 33 wide: centres 33 apart touch, 33.1 apart are clear, 32.9 apart overlap
        Overlaps("12345", 0, 0, "12345", 33, 0).ShouldBeFalse();
        Overlaps("12345", 0, 0, "12345", 33.1, 0).ShouldBeFalse();
        Overlaps("12345", 0, 0, "12345", 32.9, 0).ShouldBeTrue();
        Overlaps("12345", 0, 0, "12345", 0, 13.2).ShouldBeFalse();
        Overlaps("12345", 0, 0, "12345", 0, 13.1).ShouldBeTrue();
    }

    // Recording stubs for the DOM and the canvas; nothing here is a production hook.
    private const string StubScript = """
        globalThis.rec = { texts: [], fills: [] };
        function Node(tag) { this.tag = tag; this.attrs = {}; this.kids = []; this.textContent = undefined; this.classList = { toggle() {}, add() {}, contains() { return false; } }; }
        Node.prototype.setAttribute = function (k, v) { this.attrs[k] = String(v); };
        Node.prototype.getAttribute = function (k) { return this.attrs[k]; };
        Node.prototype.removeAttribute = function (k) { delete this.attrs[k]; };
        Node.prototype.append = function () { for (let i = 0; i < arguments.length; i++) this.kids.push(arguments[i]); };
        Node.prototype.appendChild = function (n) { this.kids.push(n); return n; };
        Node.prototype.removeChild = function (n) { this.kids.splice(this.kids.indexOf(n), 1); };
        Node.prototype.addEventListener = function () {};
        Node.prototype.querySelectorAll = function () { return []; };
        Object.defineProperty(Node.prototype, 'firstChild', { get() { return this.kids.length > 0 ? this.kids[0] : null; } });
        globalThis.Path2D = function Path2D(d) { this.d = d; };
        globalThis.document = {
          createElementNS(ns, tag) { return new Node(tag); },
          createElement(tag) {
            if (tag !== 'canvas') return new Node(tag);
            const ctx = {
              font: '', textAlign: 'start', textBaseline: 'alphabetic', fillStyle: '', strokeStyle: '', lineWidth: 1,
              save() {}, restore() {}, beginPath() {}, moveTo() {}, lineTo() {}, closePath() {}, fill() {}, stroke() {}, setLineDash() {},
              fillRect() {}, strokeRect() {}, scale() {}, translate() {}, measureText(t) { return { width: t.length * 7 }; },
              fillText(value, x, y) { rec.fills.push({ text: value, x: x, y: y, font: this.font, align: this.textAlign, baseline: this.textBaseline }); },
            };
            const canvas = new Node('canvas');
            canvas.getContext = () => ctx;
            canvas.toBlob = (done) => done({});
            return canvas;
          },
        };
        globalThis.makeSvg = () => {
          const pane = new Node('div'); pane.clientWidth = 0; pane.clientHeight = 0; pane.scrollLeft = 0; pane.scrollTop = 0;
          const svg = new Node('svg'); svg.namespaceURI = 'http://www.w3.org/2000/svg'; svg.parentElement = pane;
          return svg;
        };
        globalThis.walk = (n, out) => { out.push(n); n.kids.forEach((k) => walk(k, out)); return out; };
        globalThis.nav = { type: null, state: null, move: null, part: null, hidden: [], roles: [], dimming: false };
        globalThis.paintAll = (drawing) => {
          const svg = makeSvg();
          AwMap.render(svg, wf, nav, drawing, {});
          const screen = walk(svg, []).filter((n) => n.tag === 'text' && (n.attrs['class'] === 'trigger' || n.attrs['class'] === 'act'))
            .map((n) => ({ text: n.textContent, x: Number(n.attrs.x), y: Number(n.attrs.y), cls: n.attrs['class'], title: n.kids.filter((k) => k.tag === 'title').map((k) => k.textContent) }));
          return AwMap.picture(drawing, [], 'x.json', wf).then(() => ({
            screen: screen,
            image: rec.fills.filter((f) => f.font.indexOf('Consolas') >= 0),
          }));
        };
        globalThis.expectedLabels = (drawing) => {
          const out = drawing.edges.flatMap((e) => e.labels.map((l) => [l.text, AwGraph.labelAt(l)]));
          const seen = new Set();
          for (const line of drawing.lines) {
            if (seen.has(line.kind + line.path)) continue;
            seen.add(line.kind + line.path);
            out.push([line.label.text, AwGraph.labelAt(line.label)]);
          }
          return out.map((p) => ({ text: p[0], x: p[1].x, y: p[1].y }));
        };
        globalThis.runAll = () => AwGraph.layout(wf, everyType(), new Set(), new ELK()).then((drawing) => paintAll(drawing).then((r) => { r.expected = expectedLabels(drawing); return r; }));
        """;

    private sealed record Spot(string Text, double X, double Y);

    private sealed record Painted(Spot[] Screen, JsonElement ScreenRaw, JsonElement Image, Spot[] Expected);

    private static JsHost MapHost(string exportJson)
    {
        var host = new JsHost("vendor/elk.bundled.js", "export-model.js", "viewer-graph.js", "viewer-detail.js", "viewer-motion.js", "viewer-map.js");
        host.Run(DumpScript);
        host.Run($"globalThis.wf = AwExport.parse({JsHost.Literal(exportJson)}, 'x.json').workflow;");
        host.Run(StubScript);
        return host;
    }

    private static Spot[] Spots(JsonElement list) => [.. list.EnumerateArray().Select(e => new Spot(e.GetProperty("text").GetString()!, Math.Round(e.GetProperty("x").GetDouble(), 2), Math.Round(e.GetProperty("y").GetDouble(), 2)))];

    private static Painted Paint(string exportJson)
    {
        var json = MapHost(exportJson).EvalAsync("runAll()");
        return new Painted(Spots(json.GetProperty("screen")), json.GetProperty("screen"), json.GetProperty("image"), Spots(json.GetProperty("expected")));
    }

    private static readonly string[] PaintedSamples = ["readme.workflow.yaml", "agentworkflow.workflow.yaml"];

    private static Spot[] Sorted(IEnumerable<Spot> spots) => [.. spots.OrderBy(s => s.Text, StringComparer.Ordinal).ThenBy(s => s.X).ThenBy(s => s.Y)];

    // TC7
    [Fact]
    public void The_image_paints_every_label_once_at_its_layout_position_with_the_screen_font_and_text()
    {
        foreach (var name in PaintedSamples)
        {
            var painted = Paint(WorkflowExportTests.Export(Path.Combine(Samples, name)));

            painted.Expected.ShouldNotBeEmpty();
            var image = painted.Image.EnumerateArray().ToList();
            Sorted(Spots(painted.Image)).ShouldBe(Sorted(painted.Expected), name);
            image.ShouldAllBe(f => f.GetProperty("font").GetString() == "11px Consolas, monospace" && f.GetProperty("align").GetString() == "center" && f.GetProperty("baseline").GetString() == "middle");
        }
    }

    // TC8
    [Fact]
    public void The_screen_draws_every_label_at_its_layout_position_with_the_full_trigger_in_a_title()
    {
        foreach (var name in PaintedSamples)
        {
            var painted = Paint(WorkflowExportTests.Export(Path.Combine(Samples, name)));

            Sorted(painted.Screen).ShouldBe(Sorted(painted.Expected), name);
            foreach (var shown in painted.ScreenRaw.EnumerateArray())
            {
                shown.GetProperty("title").GetArrayLength().ShouldBe(1);
                shown.GetProperty("title")[0].GetString()!.ShouldStartWith(shown.GetProperty("text").GetString()!.TrimEnd('\u2026'));
            }
        }

        var css = File.ReadAllText(Path.Combine(SourceTree.Root, "viewer", "viewer.css"));
        foreach (var selector in new[] { @"\.edge \.trigger", @"\.wire \.act" })
        {
            var rule = Regex.Match(css, @"^\.sheet " + selector + @" \{(?<body>[^}]*)\}", RegexOptions.Multiline);
            rule.Success.ShouldBeTrue(selector);
            rule.Groups["body"].Value.ShouldContain("text-anchor: middle");
            rule.Groups["body"].Value.ShouldContain("dominant-baseline: central");
        }

        File.ReadAllText(Path.Combine(SourceTree.Root, "viewer", "viewer-map.js")).ShouldNotContain("labelPoint");
    }

    // TC9
    [Fact]
    public void Screen_and_image_place_the_same_labels_at_the_same_points()
    {
        foreach (var name in PaintedSamples)
        {
            var painted = Paint(WorkflowExportTests.Export(Path.Combine(Samples, name)));

            Sorted(Spots(painted.Image)).ShouldBe(Sorted(painted.Screen), name);
        }
    }

    // TC11
    [Fact]
    public void Triggers_over_thirty_characters_are_cut_but_keep_the_whole_text_in_full()
    {
        var long29 = new string('a', 29);
        var long30 = new string('b', 30);
        var long31 = new string('c', 31);
        var json = Fixture("labels-three-moves.json").Replace("\"a1\"", $"\"{long29}\"").Replace("\"a2\"", $"\"{long30}\"").Replace("\"b1\"", $"\"{long31}\"");

        var dump = Laid(GraphHost(json));

        var labels = dump.Edges.SelectMany(e => e.Labels).ToList();
        labels.Select(l => l.Text).ShouldBe([long29, long30, new string('c', 29) + "\u2026"], ignoreOrder: true);
        labels.Select(l => l.Full).ShouldBe([long29, long30, long31], ignoreOrder: true);
        labels.ShouldAllBe(l => Math.Abs(l.W - l.Text.Length * CharWidth) < 0.001 && Math.Abs(l.H - BoxHeight) < 0.001);
        var painted = Paint(json);
        painted.ScreenRaw.EnumerateArray().Select(s => s.GetProperty("title")[0].GetString()).ShouldBe([long29, long30, long31], ignoreOrder: true);
    }

    // TC12
    [Fact]
    public void A_wire_group_label_joins_the_distinct_triggers_of_its_members()
    {
        var dump = SampleLayout(Path.Combine(Samples, "agentworkflow.workflow.yaml"));

        var joined = 0;
        foreach (var group in dump.Lines.GroupBy(l => (l.Type, l.ToType, l.Kind)))
        {
            var expected = string.Join(", ", group.Select(l => l.Trigger).Distinct());
            group.First().Label.Full.ShouldBe(expected);
            if (group.Select(l => l.Trigger).Distinct().Count() > 1) joined++;
        }

        joined.ShouldBeGreaterThan(0);
    }

    // TC13
    [Fact]
    public void Every_label_sits_next_to_its_own_route_on_every_sample_and_fixture()
    {
        var found = new List<string>();
        foreach (var file in SampleFiles())
        {
            found.AddRange(OffRoute(Path.GetFileName(file), SampleLayout(file)));
        }

        found.AddRange(OffRoute("labels-three-moves.json", Laid(GraphHost(Fixture("labels-three-moves.json")))));

        found.ShouldBeEmpty();
    }

    // TC14
    [Fact]
    public async Task A_dense_pair_lays_out_in_bounded_time_with_every_label_apart()
    {
        var task = Task.Run(() => Laid(GraphHost(Fixture("labels-dense.json"))), TestContext.Current.CancellationToken);

        var dump = await task.WaitAsync(TimeSpan.FromSeconds(120), TestContext.Current.CancellationToken);

        var labels = dump.Edges.SelectMany(e => e.Labels).ToList();
        labels.Count.ShouldBe(16);
        Collisions("labels-dense.json", "t", "state map", labels).ShouldBeEmpty();
        OffRoute("labels-dense.json", dump).ShouldBeEmpty();
    }

    // TC15
    [Fact]
    public void Layout_places_labels_the_same_way_every_time()
    {
        foreach (var json in new[] { WorkflowExportTests.Export(Path.Combine(Samples, "readme.workflow.yaml")), Fixture("labels-three-moves.json") })
        {
            var host = GraphHost(json);

            Laid(host).ShouldBe(Laid(host), new DumpComparer());
        }
    }

    private sealed class DumpComparer : IEqualityComparer<Dump>
    {
        public bool Equals(Dump? x, Dump? y) => Flat(x!) == Flat(y!);

        public int GetHashCode(Dump obj) => Flat(obj).GetHashCode();

        private static string Flat(Dump d) => string.Join("|", d.Edges.SelectMany(e => e.Labels).Concat(d.Lines.Select(l => l.Label)).Select(l => $"{l.Text}@{l.Cx},{l.Cy},{l.W},{l.H}"));
    }

    // TC16
    [Fact]
    public void A_type_without_moves_has_no_edges_and_no_wire_labels_and_draws_nothing_extra()
    {
        var json = Fixture("labels-three-moves.json").Replace("{\"trigger\":\"a1\",\"to\":\"B\",\"roles\":[\"x\"]},{\"trigger\":\"a2\",\"to\":\"B\",\"roles\":[\"x\"]}", "").Replace("{\"trigger\":\"b1\",\"to\":\"A\",\"roles\":[\"x\"]}", "");

        var dump = Laid(GraphHost(json));
        var painted = Paint(json);

        dump.Edges.ShouldBeEmpty();
        dump.Lines.ShouldBeEmpty();
        painted.Screen.ShouldBeEmpty();
        painted.Image.GetArrayLength().ShouldBe(0);
    }

    // TC17
    [Fact]
    public void A_trigger_that_looks_like_markup_reaches_the_page_only_as_text()
    {
        const string hostile = "<img src=x onerror=alert(1)>";
        var json = Fixture("labels-three-moves.json").Replace("\"b1\"", JsHost.Literal(hostile));

        var painted = Paint(json);

        painted.Screen.Select(s => s.Text).ShouldContain(hostile.Length > 30 ? hostile[..29] + "\u2026" : hostile);
        painted.Image.EnumerateArray().Select(f => f.GetProperty("text").GetString()).ShouldContain(hostile.Length > 30 ? hostile[..29] + "\u2026" : hostile);
    }

    // TC18
    [Fact]
    public void The_graph_exports_the_label_helpers_and_the_map_keeps_its_keys()
    {
        var host = GraphHost(Fixture("labels-three-moves.json"));

        host.Eval("typeof AwGraph.labelAt + typeof AwGraph.shorten").GetString().ShouldBe("functionfunction");
        host.Eval("AwGraph.LABEL_MAX").GetInt32().ShouldBe(30);
        host.Eval("AwGraph.shorten('abcdef', 4)").GetString().ShouldBe("abc\u2026");
        var at = host.Eval("AwGraph.labelAt({ x: 10, y: 20, width: 40, height: 10 })");
        at.GetProperty("x").GetDouble().ShouldBe(30);
        at.GetProperty("y").GetDouble().ShouldBe(25);
    }
}
