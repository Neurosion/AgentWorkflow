using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Flows;
using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// The pages around the explorer: how workflows work, the key, the opening explanation and the all-types details.
public sealed class ViewerPagesTests
{
    private const string Reader = """
        (function () {
          const all = (node, test) => (test(node) ? [node] : []).concat(...node.kids.map((k) => all(k, test)));
          const has = (name) => (node) => node.classList.contains(name);
          const byId = (id) => document.getElementById(id);
          const rows = () => all(byId('guide'), (n) => n.attrs['data-type'] !== undefined);
          const row = (type) => rows().find((r) => r.attrs['data-type'] === type);
          globalThis.pages = {
            all, has, rows, row,
            pick: (type) => all(row(type), has('move-pick'))[0],
            links: (type) => all(row(type), has('link')),
            fields: (type) => {
              const result = {};
              for (const field of all(row(type), has('field'))) result[field.kids[0].textContent] = field.kids[1].kids.map((k) => k.textContent).filter((t) => t !== ', ');
              return result;
            },
            tags: (id, tag) => all(byId(id), (n) => n.tag === tag).map((n) => n.textContent),
            leaves: (ids) => {
              const result = [];
              ids.forEach((id) => all(byId(id), (n) => n.kids.length === 0 && n.own !== '').forEach((n) => result.push(n.own)));
              return result;
            },
          };
        })();
        """;

    private static readonly Regex Probe = new("(?<![A-Za-z0-9-])(story|spike|analyst|architect|qa|dev|backlog|architected|in-review|test-planned)(?![A-Za-z0-9-])", RegexOptions.IgnoreCase);

    private static readonly string Samples = Path.Combine(SourceTree.Root, "samples");
    private static readonly Lazy<string> AgentWorkflowSample = new(() => WorkflowExportTests.Export(Path.Combine(Samples, "agentworkflow.workflow.yaml")));

    private static string How() => File.ReadAllText(Path.Combine(SourceTree.Root, "viewer", "how.html"));

    private static string Plain(string html) => Regex.Replace(Regex.Replace(html, "<[^>]*>", " "), @"\s+", " ").Trim();

    private static ViewerPage Open(string export, string search = "?url=x.json")
    {
        var page = ViewerPage.Boot(search, p =>
        {
            p.Route("x.json", export);
            p.Run(FlatLayout);
        });
        page.WorkflowShown(JsonNode.Parse(export)!["workflow"]!["id"]!.GetValue<string>());
        page.Run(Reader);
        return page;
    }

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

    private static string[] Strings(ViewerPage page, string expression) => [.. page.Eval(expression).EnumerateArray().Select(e => e.GetString()!)];

    private static void Tab(ViewerPage page, string label) => page.Run($"document.getElementById('tabs').kids.find((t) => t.textContent === {JsHost.Literal(label)}).click();");

    private static string WithSource(string export, string source)
    {
        var doc = JsonNode.Parse(export)!;
        doc["source"] = source;
        return doc.ToJsonString();
    }

    private static string WithGlossary(string export)
    {
        var doc = JsonNode.Parse(export)!;
        doc["glossary"] = JsonNode.Parse(AgentWorkflowSample.Value)!["glossary"]!.DeepClone();
        return doc.ToJsonString();
    }

    // PG-1
    [Fact]
    public void The_header_links_to_a_page_that_says_how_workflows_work()
    {
        var index = File.ReadAllText(Path.Combine(SourceTree.Root, "viewer", "index.html"));
        var header = Regex.Match(index, "<header class=\"topbar\">(.*?)</header>", RegexOptions.Singleline).Groups[1].Value;
        var how = How();

        header.ShouldContain("<a href=\"how.html\">How workflows work</a>");
        Regex.Match(how, "<title>(.*?)</title>").Groups[1].Value.ShouldBe("How workflows work");
        how.ShouldContain("<a href=\"index.html\">");
        Regex.Matches(how, "<h2>(.*?)</h2>").Select(m => m.Groups[1].Value).ShouldBe(["The parts of a workflow", "What happens in a move", "What starts a move"]);
        var order = Regex.Match(how, "<ol>(.*?)</ol>", RegexOptions.Singleline).Groups[1].Value;
        Regex.Matches(order, "<strong>(.*?)</strong>").Select(m => m.Groups[1].Value).ShouldBe(["Guards", "Before", "State change and do", "Effects", "After"]);
        Plain(order).ShouldContain("the lease is taken if the move says so");
        var triggers = how[how.IndexOf("<h2>What starts a move</h2>", StringComparison.Ordinal)..];
        Regex.Matches(triggers, "<strong>(.*?)</strong>").Select(m => m.Groups[1].Value).ShouldBe(["A caller", "An <code>on</code> event", "An effect"]);
        foreach (var word in new[] { "trigger", "child-settled", "lease-expired" }) triggers.ShouldContain(word);
        Probe.Matches(Plain(how)).Select(m => m.Value).ShouldBeEmpty();
    }

    // PG-2
    [Fact]
    public void The_key_button_lists_every_term_and_symbol_with_its_meaning()
    {
        var page = Open(AgentWorkflowSample.Value);
        var glossary = JsonNode.Parse(AgentWorkflowSample.Value)!["glossary"]!.AsArray();
        var terms = glossary.Select(g => g!["term"]!.GetValue<string>()).ToList();
        var meanings = glossary.Select(g => g!["text"]!.GetValue<string>()).ToList();
        terms.ShouldNotBeEmpty();
        page.Hidden("key-section").ShouldBeTrue();

        page.Click("key");

        page.Hidden("key-section").ShouldBeFalse();
        page.Eval("document.getElementById('key').getAttribute('aria-expanded')").GetString().ShouldBe("true");
        Strings(page, "pages.tags('key-section', 'dt')").ShouldBe([.. terms, .. Strings(page, "AwGuide.SYMBOLS.map((s) => s.symbol)")]);
        Strings(page, "pages.tags('key-section', 'dd')").ShouldBe([.. meanings, .. Strings(page, "AwGuide.SYMBOLS.map((s) => s.meaning)")]);

        page.Click("key");

        page.Hidden("key-section").ShouldBeTrue();
        page.Eval("document.getElementById('key').getAttribute('aria-expanded')").GetString().ShouldBe("false");
    }

    [Fact]
    public void A_failed_load_takes_the_key_and_the_opening_away()
    {
        var page = Open(WithSource(AgentWorkflowSample.Value, "# Opening words.\n"));
        page.Click("key");

        page.LoadAddress("missing.json");

        page.Hidden("key-section").ShouldBeTrue();
        page.Text("key-section").ShouldBeEmpty();
        page.Hidden("opening").ShouldBeTrue();
        page.Text("opening").ShouldBeEmpty();
        page.Eval("document.getElementById('key').disabled").GetBoolean().ShouldBeTrue();
    }

    // PG-2 extra
    [Fact]
    public void Every_term_label_on_the_cards_of_a_shipped_sample_is_in_its_key()
    {
        var samples = Directory.GetFiles(Samples, "*.workflow.yaml").Concat(Directory.GetFiles(Path.Combine(Samples, "features"), "*.workflow.yaml")).ToList();
        var shown = 0;
        foreach (var sample in samples)
        {
            var page = Open(WorkflowExportTests.Export(sample));
            page.Click("key");
            page.Click("expand");

            var missing = Strings(page, """
                (() => {
                  const guide = document.getElementById('guide');
                  const labels = new Set();
                  const collect = () => pages.all(guide, (n) => n.tag === 'dt' || n.classList.contains('term')
                    || (n.tag === 'b' && (n.parent.classList.contains('field') || n.parent.classList.contains('mark'))))
                    .forEach((n) => labels.add(n.classList.contains('actor') ? n.textContent.slice(2) : n.textContent));
                  const nodes = pages.all(document.getElementById('diagram'), pages.has('node')).map((n) => n.attrs['data-key']);
                  for (const key of nodes) {
                    pages.all(document.getElementById('diagram'), pages.has('node')).find((n) => n.attrs['data-key'] === key).click();
                    const count = pages.all(guide, pages.has('move-pick')).length;
                    for (let i = 0; i < count; i++) {
                      pages.all(guide, pages.has('move-pick'))[i].click();
                      collect();
                    }
                    collect();
                  }
                  const terms = pages.tags('key-section', 'dt');
                  globalThis.__labels = labels.size;
                  return [...labels].filter((label) => !terms.includes(label));
                })()
                """);

            missing.ShouldBeEmpty(Path.GetFileName(sample));
            shown += page.Eval("__labels").GetInt32();
        }

        shown.ShouldBeGreaterThan(samples.Count);
    }

    // PG-3
    [Fact]
    public void The_opening_comment_is_shown_in_full_above_the_explorer()
    {
        var page = Open(WithSource(AgentWorkflowSample.Value, "# First words\n# go on.\n#\n# Second paragraph.\nversion: 1\n# not opening\n"));

        page.Hidden("opening").ShouldBeFalse();
        Strings(page, "pages.tags('opening', 'p')").ShouldBe(["First words go on.", "Second paragraph."]);

        var none = Open(WithSource(AgentWorkflowSample.Value, "version: 1\n# later\n"));

        none.Hidden("opening").ShouldBeTrue();
        none.Text("opening").ShouldBeEmpty();
        var index = File.ReadAllText(Path.Combine(SourceTree.Root, "viewer", "index.html"));
        index.IndexOf("id=\"opening\"", StringComparison.Ordinal).ShouldBeInRange(0, index.IndexOf("id=\"panes\"", StringComparison.Ordinal));
    }

    // PG-4
    [Fact]
    public void All_types_details_list_what_each_type_creates()
    {
        var page = Open(AgentWorkflowSample.Value);
        var types = JsonNode.Parse(AgentWorkflowSample.Value)!["types"]!.AsArray();
        var names = types.Select(t => t!["name"]!.GetValue<string>()).ToList();
        var creating = 0;

        Strings(page, "pages.rows().map((r) => r.attrs['data-type'])").ShouldBe(names);
        foreach (var type in types)
        {
            var name = type!["name"]!.GetValue<string>();
            var files = type["states"]!.AsArray().SelectMany(s => s!["moves"]!.AsArray())
                .SelectMany(m => m!["output"]?["files"]?.AsArray().Select(f => f!.GetValue<string>()) ?? []).ToHashSet(StringComparer.Ordinal);
            var expected = names.Where(files.Contains).Select(n => page.Eval($"(() => {{ const l = AwDetail.typeLabel(AwExport.parse(__net.routes['x.json'].body, 'x').workflow, '{n}'); return l.id === undefined ? l.text : l.text + ' ' + l.id; }})()").GetString()!).ToList();
            creating += expected.Count;

            Strings(page, $"(pages.fields('{name}').Creates || [])").ShouldBe(expected, ignoreOrder: false, name);
        }

        creating.ShouldBeGreaterThan(0);
    }

    // PG-4
    [Fact]
    public void A_type_picked_in_the_overview_lists_its_relations_and_each_link_selects_that_move()
    {
        var page = Open(AgentWorkflowSample.Value);
        page.Run("globalThis.wf = AwExport.parse(__net.routes['x.json'].body, 'x').workflow;");
        var names = Strings(page, "wf.types.map((t) => t.name)");
        var clicked = new HashSet<string>(StringComparer.Ordinal);

        foreach (var name in names)
        {
            var expected = page.Eval($$"""
                (() => {
                  const related = AwGuide.relations(wf, '{{name}}');
                  const shown = (type) => { const label = AwDetail.typeLabel(wf, type); return label.id === undefined ? label.text : label.text + ' ' + label.id; };
                  return [['creates', 'Creates'], ['runs', 'Runs'], ['checks', 'Checks'], ['createdBy', 'Created from'], ['runBy', 'Run from'], ['checkedBy', 'Checked from']]
                    .filter(([key]) => related[key].length > 0)
                    .flatMap(([key, label]) => related[key].flatMap((entry) => entry.moves.map((m) => ({
                      label, other: entry.type, type: m.type, state: m.state, trigger: m.trigger,
                      text: shown(m.type) + ' \u00B7 ' + (m.state === null ? 'any open state' : m.state) + ' \u00B7 ' + m.trigger }))));
                })()
                """).EnumerateArray().ToList();
            page.Run($"pages.pick('{name}').click();");

            page.Eval($"pages.pick('{name}').getAttribute('aria-expanded')").GetString().ShouldBe("true");
            Strings(page, $"pages.links('{name}').map((l) => l.textContent)").ShouldBe(expected.Select(e => e.GetProperty("text").GetString()!), ignoreOrder: false, name);
            Strings(page, $"Object.keys(pages.fields('{name}'))").ShouldBe(expected.Select(e => e.GetProperty("label").GetString()!).Distinct(), ignoreOrder: false, name);
            page.Run($"pages.pick('{name}').click();");
            page.Eval($"pages.links('{name}').length").GetInt32().ShouldBe(0);

            for (var i = 0; i < expected.Count; i++)
            {
                var link = expected[i];
                var label = link.GetProperty("label").GetString()!;
                var type = link.GetProperty("type").GetString()!;
                var trigger = link.GetProperty("trigger").GetString()!;
                var other = link.GetProperty("other").GetString()!;
                var target = type == name ? other : name;
                page.Run($"pages.pick('{name}').click(); pages.links('{name}')[{i}].click();");

                page.Eval("document.getElementById('subtitle').textContent").GetString()!.ShouldStartWith($"Type {page.Eval($"(() => {{ const l = AwDetail.typeLabel(wf, '{type}'); return l.id === undefined ? l.text : l.text + ' ' + l.id; }})()").GetString()}");
                if (link.GetProperty("state").ValueKind == JsonValueKind.String) page.Text("title").ShouldBe(link.GetProperty("state").GetString()!);
                var selected = page.Eval($$"""
                    (() => {
                      const card = pages.all(document.getElementById('guide'), (n) => n.classList.contains('sel') && n.attrs['data-move'] !== undefined)[0];
                      const move = wf.types.find((t) => t.name === '{{type}}').states.find((s) => s.name === document.getElementById('title').textContent).moves[Number(card.attrs['data-move'])];
                      const lines = AwGraph.lines(wf).filter((l) => l.type === '{{type}}' && l.trigger === move.trigger && l.toType === '{{target}}');
                      return [move.trigger, String(lines.length > 0 || move.files.includes('{{target}}'))];
                    })()
                    """).EnumerateArray().Select(e => e.GetString()!).ToList();
                selected.ShouldBe([trigger, "true"], $"{name} {label} {type}");
                clicked.Add(label);
                Tab(page, "All types");
            }
        }

        clicked.ShouldBe(["Creates", "Runs", "Checks", "Created from", "Run from", "Checked from"], ignoreOrder: true);
    }

    [Fact]
    public void A_type_row_in_the_overview_still_opens_its_type()
    {
        var page = Open(AgentWorkflowSample.Value);

        page.Run("pages.all(pages.row('task'), pages.has('go'))[0].click();");

        page.Text("subtitle").ShouldStartWith("Type task");
    }

    [Fact]
    public void A_picked_type_with_no_relations_says_so()
    {
        var doc = JsonNode.Parse(AgentWorkflowSample.Value)!;
        var alone = JsonNode.Parse("""{"name":"alone","initial":"open","fileScope":false,"states":[{"name":"open","terminal":true,"moves":[]}]}""");
        doc["types"]!.AsArray().Add(alone);
        var page = Open(doc.ToJsonString());

        page.Run("pages.pick('alone').click();");

        Strings(page, "pages.all(pages.row('alone'), pages.has('muted')).map((n) => n.textContent)").ShouldBe(["No links to other types."]);
        page.Run("pages.pick('task').click();");
        Strings(page, "pages.all(pages.row('task'), (n) => n.textContent === 'No links to other types.').map((n) => n.tag)").ShouldBeEmpty();
        Strings(page, "pages.all(pages.row('alone'), pages.has('muted')).map((n) => n.textContent)").ShouldBeEmpty();
    }

    // PG-5
    [Fact]
    public void Another_tab_drops_the_type_picked_in_the_overview()
    {
        var page = Open(AgentWorkflowSample.Value);
        page.Run("pages.pick('task').click();");

        Tab(page, "story");
        Tab(page, "All types");

        Strings(page, "pages.rows().map((r) => pages.pick(r.attrs['data-type']).getAttribute('aria-expanded'))").Distinct().ShouldBe(["false"]);
    }

    // PG-6
    [Fact]
    public void The_overview_shows_a_display_name_with_the_identifier_in_small_text()
    {
        var doc = JsonNode.Parse(AgentWorkflowSample.Value)!;
        var spike = doc["types"]!.AsArray().Single(t => t!["name"]!.GetValue<string>() == "spike")!;
        spike["display"] = "Research (spike)";
        var page = Open(doc.ToJsonString());

        Strings(page, "[pages.pick('spike').textContent, pages.pick('task').textContent]").ShouldBe(["Research (spike) spike", "task"]);
        Strings(page, "pages.all(pages.pick('spike'), (n) => n.tag === 'small').map((n) => n.textContent)").ShouldBe(["spike"]);
        page.Eval("pages.all(pages.pick('task'), (n) => n.tag === 'small').length").GetInt32().ShouldBe(0);
    }

    // PG-7
    [Fact]
    public void Key_opening_and_overview_take_workflow_words_only_from_the_export()
    {
        const string source = "# The Zork job flow of a zork and a blip.\n";
        var fixture = WithGlossary(WithSource(ViewerCardsTests.Fixture(), source));

        var first = Walk(fixture);
        var second = Walk(ViewerCardsTests.Renamed(fixture));

        second.Text.ShouldBe(first.Text.Select(ViewerCardsTests.Renamed));
        first.Text.ShouldContain("The Zork job flow of a zork and a blip.");
        first.Text.Where(t => Probe.IsMatch(t)).ShouldBeEmpty();
        first.Terms.ShouldNotBeEmpty();
        first.Terms.ShouldBe(Walk(AgentWorkflowSample.Value).Terms);
    }

    // The visible text with each type of the overview picked in turn, and the key's terms.
    private static (List<string> Text, string[] Terms) Walk(string export)
    {
        var page = Open(export);
        page.Click("key");
        var text = new List<string>();
        foreach (var type in JsonNode.Parse(export)!["types"]!.AsArray())
        {
            page.Run($"pages.pick('{type!["name"]!.GetValue<string>()}').click();");
            text.AddRange(Strings(page, "pages.leaves(['key-section', 'opening', 'title', 'subtitle', 'guide'])"));
        }

        return (text, Strings(page, "pages.tags('key-section', 'dt')"));
    }
}
