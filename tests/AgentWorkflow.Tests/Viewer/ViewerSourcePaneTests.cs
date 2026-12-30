using System.Text.Json.Nodes;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Flows;
using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// The definition pane of the real page, on an export the loader made: its colours and its links to the diagram and the cards.
public sealed class ViewerSourcePaneTests
{
    private const string Reader = """
        (function () {
          const all = (node, test) => (test(node) ? [node] : []).concat(...node.kids.map((k) => all(k, test)));
          const has = (name) => (node) => node.classList.contains(name);
          const byId = (id) => document.getElementById(id);
          const rows = () => byId('source').kids[0].kids;
          const cards = () => all(byId('guide'), has('mv')).filter((c) => c.attrs['data-move'] !== undefined);
          const card = (trigger) => cards().find((c) => all(c, has('trigger'))[0].textContent === trigger);
          globalThis.pane = {
            all, has, card,
            marked: (name) => rows().map((r, i) => (r.classList.contains(name) ? i : -1)).filter((i) => i >= 0),
            tokens: (i) => rows()[i].kids[1].kids.filter((k) => k.tag === 'span').map((k) => k.attrs.class + ':' + k.textContent),
            text: (i) => rows()[i].kids[1].textContent,
            click: (i) => rows()[i].fire('click'),
            open: () => cards().filter(has('sel')).map((c) => all(c, has('trigger'))[0].textContent),
            defined: () => {
              const fields = all(byId('guide'), (n) => n.classList.contains('field') && n.kids[0].textContent === 'Defined in');
              return fields.flatMap((f) => f.kids[1].kids.filter((k) => k.tag === 'button').map((k) => k.textContent));
            },
            nodes: (trigger, label) => {
              const target = card(trigger);
              if (label === 'to') return all(target, has('dest'));
              if (label === 'roles') return all(target, has('by'));
              const terms = all(target, (n) => n.tag === 'dt');
              const at = terms.find((t) => t.textContent === label);
              return [at, at.parent.kids[at.parent.kids.indexOf(at) + 1]];
            },
          };
        })();
        """;

    private static readonly string Fixture = Path.Combine(SourceTree.Root, "tests", "fixtures", "workflow-viewer", "srcpane-moves.workflow.yaml");
    private static readonly string[] Lines = File.ReadAllText(Fixture).ReplaceLineEndings("\n").Split('\n');
    private static readonly Lazy<string> Export = new(() =>
    {
        var doc = JsonNode.Parse(WorkflowExportTests.Export(Fixture))!;
        doc["glossary"] = new JsonArray();
        return doc.ToJsonString();
    });

    private static ViewerPage Open(string type, string state)
    {
        var page = ViewerPage.Boot($"?url=x.json&type={type}&state={state}", p => p.Route("x.json", Export.Value));
        page.WorkflowShown("SrcPane");
        page.Run(Reader);
        return page;
    }

    // The 0-based number of the only fixture line that reads `text`, or the `nth` of them.
    private static int Line(string text, int nth = 0) => Lines.Index().Where(l => l.Item == text).ElementAt(nth).Index;

    private static int[] Block(int from, int count) => [.. Enumerable.Range(from, count)];

    private static int[] Marked(ViewerPage page, string name) => [.. page.Eval($"pane.marked('{name}')").EnumerateArray().Select(e => e.GetInt32())];

    private static string[] Strings(ViewerPage page, string expression) => [.. page.Eval(expression).EnumerateArray().Select(e => e.GetString()!)];

    private static void Click(ViewerPage page, int line) => page.Run($"pane.click({line});");

    private static void Press(ViewerPage page, string trigger) => page.Run($"pane.all(pane.card('{trigger}'), pane.has('move-pick'))[0].click();");

    private static void Point(ViewerPage page, string trigger, string label, string type, int node = 0) =>
        page.Run($"pane.nodes('{trigger}', '{label}')[{node}].fire('{type}');");

    private static string Selection(ViewerPage page) => page.Eval("document.getElementById('title').textContent + '|' + pane.open().join(',')").GetString()!;

    // SP-1
    [Fact]
    public void Lines_are_drawn_as_classed_spans_that_keep_their_text()
    {
        var page = Open("story", "building");

        Strings(page, $"pane.tokens({Line("            to: done   # hands the story over")})").ShouldBe(["t-key:to", "t-state:done", "t-comment:# hands the story over"]);
        Strings(page, $"pane.tokens({Line("          claim: {roles: dev, to: building, lease: PT1H}")})").ShouldBe(
            ["t-key:claim", "t-key:roles", "t-role:dev", "t-key:to", "t-state:building", "t-key:lease"]);
        Strings(page, $"pane.tokens({Line("            description: \"Hands the story over.\"")})").ShouldBe(["t-key:description", "t-string:\"Hands the story over.\""]);
        Strings(page, $"pane.tokens({Line("            if: {children: {type: task, all-in: obsolete, min: 1}}")})").ShouldContain("t-number:1");
        for (var i = 0; i < Lines.Length; i++)
        {
            page.Eval($"pane.text({i})").GetString().ShouldBe(Lines[i]);
        }
    }

    // SP-2
    [Fact]
    public void A_picked_line_selects_its_state_or_move_and_a_line_of_neither_changes_nothing()
    {
        var page = Open("story", "backlog");

        Click(page, Line("      building:"));
        Selection(page).ShouldBe("building|");

        Click(page, Line("            uses: leave"));
        Selection(page).ShouldBe("building|finish");

        var before = (Selection(page), page.Search);
        foreach (var outside in new[] { "id: SrcPane", "    do: [lease-release]", "      - {for: leaving, in: non-terminal, roles: [dev], do: [unassign]}" })
        {
            Click(page, Line(outside));
            (Selection(page), page.Search).ShouldBe(before, outside);
        }

        Click(page, Line("      building:"));
        Selection(page).ShouldBe("building|");
    }

    // SP-2: the move the engine names otherwise than the definition does
    [Theory]
    [InlineData("          expire:", 5, "lease-expired")]
    [InlineData("          settle:", 5, "child-settled")]
    public void An_event_move_links_to_its_action_block_both_ways(string head, int length, string trigger)
    {
        var page = Open("story", "backlog");
        var from = Line(head);

        Click(page, from + 1);

        Selection(page).ShouldBe("building|" + trigger);
        Marked(page, "hl").ShouldBe(Block(from, length));
        Strings(page, "pane.defined()").ShouldBe([$"Lines {from + 1}-{from + length}"]);
    }

    // SP-2: the route an effect takes and the submit move share one block
    [Fact]
    public void An_effect_route_highlights_the_submit_block_and_a_line_picks_the_submit_move()
    {
        var page = Open("task", "obsolete");
        var from = Line("          obsoleted:");

        Click(page, from + 1);

        Selection(page).ShouldBe("backlog|obsoleted");
        Marked(page, "hl").ShouldBe(Block(from, 3));

        Press(page, "effect-fire");

        Selection(page).ShouldBe("backlog|effect-fire");
        Marked(page, "hl").ShouldBe(Block(from, 3));
        Strings(page, "pane.defined()").ShouldBe([$"Lines {from + 1}-{from + 3}"]);
        Point(page, "effect-fire", "On", "mouseenter");
        Marked(page, "pointed").ShouldBeEmpty();
    }

    // SP-2: the move the engine adds has no text
    [Fact]
    public void The_engine_effect_move_has_no_lines()
    {
        var page = Open("story", "done");

        Press(page, "effect");

        Selection(page).ShouldBe("done|effect");
        Marked(page, "hl").ShouldBeEmpty();
        Marked(page, "inh").ShouldBeEmpty();
        Strings(page, "pane.defined()").ShouldBeEmpty();
        Point(page, "effect", "roles", "mouseenter");
        Marked(page, "pointed").ShouldBeEmpty();
    }

    // SP-3
    [Fact]
    public void Pointing_at_a_card_row_marks_its_lines_until_the_pointer_leaves()
    {
        var page = Open("story", "building");
        Press(page, "finish");
        var to = Line("            to: done   # hands the story over");

        Point(page, "finish", "to", "mouseenter");
        Marked(page, "pointed").ShouldBe([to]);
        Point(page, "finish", "to", "mouseleave");
        Marked(page, "pointed").ShouldBeEmpty();

        Point(page, "finish", "roles", "mouseenter");
        Marked(page, "pointed").ShouldBe([Line("            roles: dev")]);

        // a row of a template and of a shared entry, on its label and on its values
        int[] does = [Line("    do: [lease-release]"), Line("      - {for: leaving, in: non-terminal, roles: [dev], do: [unassign]}")];
        Point(page, "finish", "Do", "mouseenter");
        Marked(page, "pointed").ShouldBe(does.Order());
        Point(page, "finish", "Do", "mouseleave", 1);
        Marked(page, "pointed").ShouldBeEmpty();
        Point(page, "finish", "If", "mouseenter", 1);
        Marked(page, "pointed").ShouldBe([Line("    if: {lease-claimed-by: true}")]);

        // closing the card under the pointer drops its marks
        Press(page, "finish");
        Marked(page, "pointed").ShouldBeEmpty();
    }

    // SP-4: a shared entry that defines the whole move is that move's own block, written in block or flow style
    [Theory]
    [InlineData("annotate", "      - in: non-terminal", 3)]
    [InlineData("tagged", "      - {in: non-terminal, actions: {tagged: {roles: dev}}}", 1)]
    public void A_move_a_shared_entry_defines_keeps_its_lines_marked_as_its_own(string trigger, string head, int length)
    {
        var page = Open("task", "backlog");
        var from = Line(head);

        Press(page, trigger);

        Marked(page, "hl").ShouldBe(Block(from, length));
        Marked(page, "inh").ShouldBeEmpty();
        Strings(page, "pane.defined()").ShouldBe([length == 1 ? $"Line {from + 1}" : $"Lines {from + 1}-{from + length}"]);
    }

    // SP-4
    [Fact]
    public void Lines_a_move_takes_from_elsewhere_are_marked_apart_and_named_on_the_card()
    {
        var page = Open("story", "building");
        var own = Line("          finish:");
        var leave = Line("  leave:");
        var shared = Line("      - {for: leaving, in: non-terminal, roles: [dev], do: [unassign]}");

        Press(page, "finish");

        Marked(page, "hl").ShouldBe(Block(own, 5));
        Marked(page, "inh").ShouldBe([.. Block(leave, 3), shared]);
        Strings(page, "pane.defined()").ShouldBe(
        [
            $"Lines {own + 1}-{own + 5}",
            $"actions > leave \u00B7 Lines {leave + 1}-{leave + 3}",
            $"shared > in: non-terminal \u00B7 Line {shared + 1}",
        ]);

        Press(page, "finish");

        Marked(page, "inh").ShouldBeEmpty();
    }
}
