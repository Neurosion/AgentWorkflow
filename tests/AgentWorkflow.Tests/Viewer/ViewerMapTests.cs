using System.Text.Json;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// Names and role marks on the diagram of the real page, read back from the DOM stub and a recording canvas.
public sealed class ViewerMapTests
{
    // ELK interpreted in Jint takes over ten seconds a layout, and no test here reads geometry: this one puts everything at the origin.
    private const string FlatLayout = """
        globalThis.ELK = function () {
          const place = (node) => {
            Object.assign(node, { x: 0, y: 0, width: node.width || 1, height: node.height || 1 });
            (node.children || []).forEach(place);
            (node.edges || []).forEach((edge) => (edge.labels || []).forEach((label) => Object.assign(label, { x: 0, y: 0 })));
          };
          this.layout = (graph) => { place(graph); return Promise.resolve(graph); };
        };
        """;

    private const string Reader = """
        (function () {
          const all = (node, test) => (test(node) ? [node] : []).concat(...node.kids.map((k) => all(k, test)));
          const has = (name) => (node) => node.classList.contains(name);
          const byId = (id) => document.getElementById(id);
          const colour = (node) => node.attrs.class.split(' ').find((c) => c.startsWith('role-c'));
          const region = (type) => all(byId('diagram'), (n) => n.classList.contains('region') && n.attrs['data-type'] === type)[0];
          const painted = [];
          const create = document.createElement;
          document.createElement = (tag) => {
            const node = create(tag);
            if (tag !== 'canvas') return node;
            const ctx = new Proxy({ fillText: (value) => painted.push(value), measureText: (t) => ({ width: t.length }) }, { get: (own, key) => own[key] || (() => {}) });
            node.getContext = () => ctx;
            node.toBlob = (done) => done({});
            return node;
          };
          globalThis.Path2D = function () {};
          globalThis.Blob = globalThis.Blob || function () {};
          globalThis.map = {
            painted,
            regionText: (type) => all(region(type), has('name'))[0].textContent,
            regionLabel: (type) => all(region(type), has('head'))[0].attrs['aria-label'],
            tips: () => all(byId('diagram'), (n) => n.tag === 'title' && n.parent.classList.contains('route')).map((n) => n.textContent),
            legend: () => all(byId('legend'), has('role-btn')).map((n) => [n.attrs['data-role'], colour(n), all(n, has('glyph'))[0].textContent].join('|')),
            words: (key) => all(all(byId('diagram'), (n) => n.attrs['data-key'] === key)[0], has('does')).map((n) => n.textContent),
            textRows: (key) => all(all(byId('diagram'), (n) => n.attrs['data-key'] === key)[0], (n) => n.tag === 'text' && (has('label')(n) || has('does')(n))).map((n) => Number(n.attrs.y)),
            showKind: (kind) => all(byId('legend'), (n) => n.tag === 'input')[['creates', 'runs', 'checks'].indexOf(kind)].fire('change'),
            glyphs: (key) => all(all(byId('diagram'), (n) => n.attrs['data-key'] === key)[0], has('glyph')).map((n) => [all(n, (t) => t.tag === 'title')[0].textContent, colour(n), n.own].join('|')),
          };
        })();
        """;

    private static readonly string Export = File.ReadAllText(Path.Combine(SourceTree.Root, "tests", "fixtures", "workflow-viewer", "map-types.json"));

    private static ViewerPage Open()
    {
        var page = ViewerPage.Boot("?url=x.json&type=spike&state=open", p =>
        {
            p.Route("x.json", Export);
            p.Run(FlatLayout);
            p.Run(Reader);
        });
        page.WorkflowShown("MapTypes");
        return page;
    }

    private static string[] Strings(ViewerPage page, string expression) => [.. page.Eval(expression).EnumerateArray().Select(e => e.GetString()!)];

    private static string Value(ViewerPage page, string expression) => page.Eval(expression).GetString()!;

    // MP-1
    [Fact]
    public void A_state_box_says_what_its_moves_create_until_that_line_kind_is_hidden()
    {
        var page = Open();
        const string words = "Creates task";

        Strings(page, "map.words('spike/open')").ShouldBe([words]);
        Strings(page, "map.words('spike/done')").ShouldBeEmpty();
        page.Eval("((rows) => rows.length === 2 && rows[0] < rows[1])(map.textRows('spike/open'))").GetBoolean().ShouldBeTrue("the name sits above the words");
        page.Click("image");
        Strings(page, "map.painted.filter((t) => t.startsWith('Creates '))").ShouldBe([words]);

        page.Run("map.showKind('creates');");
        Strings(page, "map.words('spike/open')").ShouldBeEmpty();

        page.Run("map.showKind('creates');");
        Strings(page, "map.words('spike/open')").ShouldBe([words]);
    }

    // Long sentences wrap between words, and the layout makes each box tall enough for its rows.
    [Fact]
    public void A_long_sentence_wraps_inside_a_box_sized_for_its_rows()
    {
        var host = new JsHost("vendor/elk.bundled.js", "export-model.js", "viewer-graph.js");
        host.Run($"globalThis.wf = AwExport.parse({JsHost.Literal(Export)}, 'x.json').workflow;");
        const string sentence = "Runs moves on Research (spike), task, code-review and security-review";

        var boxes = host.EvalAsync($$"""
            AwGraph.layout(wf, new Set(['spike']), new Set(), new ELK(), (type, state) => state === 'open' ? [{{JsHost.Literal(sentence)}}] : [])
              .then((d) => d.nodes.map((n) => ({ state: n.state, width: n.width, height: n.height, nameDy: n.nameDy, rows: n.rows })))
            """);

        var open = boxes.EnumerateArray().Single(b => b.GetProperty("state").GetString() == "open");
        var rows = open.GetProperty("rows").EnumerateArray().ToList();
        rows.Count.ShouldBeGreaterThan(1);
        string.Join(' ', rows.Select(r => r.GetProperty("text").GetString())).ShouldBe(sentence);
        rows.ShouldAllBe(r => r.GetProperty("text").GetString()!.Length * 6.6 <= open.GetProperty("width").GetDouble());
        open.GetProperty("height").GetDouble().ShouldBeGreaterThan(rows[^1].GetProperty("dy").GetDouble());
        rows[0].GetProperty("dy").GetDouble().ShouldBeGreaterThan(open.GetProperty("nameDy").GetDouble());
        var done = boxes.EnumerateArray().Single(b => b.GetProperty("state").GetString() == "done");
        done.GetProperty("height").GetDouble().ShouldBe(46);
        done.GetProperty("rows").GetArrayLength().ShouldBe(0);
    }

    // MP-3
    [Fact]
    public void The_diagram_names_a_type_by_its_display_name_with_the_identifier()
    {
        var page = Open();

        Value(page, "map.regionText('spike')").ShouldEndWith(" Research (spike) (spike)");
        Value(page, "map.regionLabel('spike')").ShouldBe("Type Research (spike) (spike)");
        Value(page, "map.regionText('task')").ShouldEndWith(" task");
        Value(page, "map.regionLabel('task')").ShouldBe("Type task");
        Strings(page, "map.tips()").ShouldBe(["Research (spike) (spike) \u2192 task\ncreates: file"]);

        page.Click("image");

        Strings(page, "map.painted.filter((t) => t.includes('spike') || t.endsWith(' task') && !t.startsWith('Creates '))")
            .Select(t => t.TrimStart('\u25BE', '\u25B8', ' '))
            .ShouldBe(["Research (spike) (spike)", "task"], ignoreOrder: true);
    }

    // MP-2
    [Fact]
    public void Each_role_keeps_one_colour_and_shape_in_the_legend_and_on_the_states()
    {
        var page = Open();

        Strings(page, "map.legend()").ShouldBe(["dev|role-c0|\u25CF", "qa|role-c1|\u25A0", "ba|role-c2|\u25B2"]);
        Strings(page, "map.glyphs('spike/open')").ShouldBe(["dev|role-c0|\u25CF", "qa|role-c1|\u25A0", "ba|role-c2|\u25B2"]);
    }
}
