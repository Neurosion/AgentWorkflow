using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Flows;
using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// The move cards, state facts and names of the real page, read back from the DOM stub.
public sealed class ViewerCardsTests
{
    private const string Markup = "<img src=x onerror=alert(1)>";

    // Reads the drawn page: cards with their rows, and every piece of text with the name classes around it.
    private const string Reader = """
        (function () {
          const all = (node, test) => (test(node) ? [node] : []).concat(...node.kids.map((k) => all(k, test)));
          const has = (name) => (node) => node.classList.contains(name);
          const byId = (id) => document.getElementById(id);
          const one = (node, name) => all(node, has(name))[0];
          const texts = (node, name) => all(node, has(name)).map((n) => n.textContent);
          const cards = () => all(byId('guide'), has('mv')).filter((c) => c.attrs['data-move'] !== undefined);
          const rows = (card) => {
            const result = {};
            for (const list of all(card, (n) => n.tag === 'dl')) {
              for (let i = 0; i < list.kids.length; i += 2) result[list.kids[i].textContent] = list.kids[i + 1].kids.map((d) => d.textContent);
            }
            return result;
          };
          const card = (trigger) => cards().find((c) => one(c, 'trigger').textContent === trigger);
          globalThis.ui = {
            all, one, texts, cards, card,
            triggers: () => cards().map((c) => one(c, 'trigger').textContent),
            rows: (trigger) => rows(card(trigger)),
            by: (trigger) => one(card(trigger), 'by').textContent,
            explain: (trigger) => one(card(trigger), 'explain').textContent,
            intro: () => texts(one(byId('guide'), 'intro'), 'explain'),
            marks: (trigger) => texts(card(trigger), 'mark'),
            fields: () => {
              const result = {};
              for (const field of all(one(byId('guide'), 'intro'), has('field'))) result[field.kids[0].textContent] = field.kids[1].kids.map((k) => k.textContent).join('');
              return result;
            },
            labelRows: () => all(byId('guide'), (n) => n.tag === 'b' && n.textContent === 'Labels')[0].parent.kids[1].kids.map((n) => n.textContent),
            rowLabels: () => all(byId('guide'), (n) => n.tag === 'dt' || (n.tag === 'b' && n.parent.classList.contains('field')) || (n.tag === 'b' && n.parent.classList.contains('mark'))).map((n) => n.textContent),
            leaves: (ids) => {
              const result = [];
              const walk = (node, named) => {
                const inside = named || ['type-name', 'state-name', 'actor'].some((c) => node.classList.contains(c));
                if (node.kids.length === 0) { if (node.own !== '') result.push({ text: node.own, named: inside }); return; }
                node.kids.forEach((k) => walk(k, inside));
              };
              ids.forEach((id) => walk(byId(id), false));
              return result;
            },
            tabs: (id) => byId(id).kids.map((k) => k.textContent),
            chips: (node) => all(node, has('actor')).map((n) => n.textContent + '|' + n.attrs.class.split(' ').find((c) => c.startsWith('role-c'))),
          };
        })();
        """;

    private static readonly string Fixtures = Path.Combine(SourceTree.Root, "tests", "fixtures", "workflow-viewer");
    private static readonly Lazy<string> Glossary = new(() => JsonNode.Parse(Sample("06-guards-and-output"))!["glossary"]!.ToJsonString());

    private static readonly Dictionary<string, string> Renames = new(StringComparer.Ordinal)
    {
        ["Zork job"] = "Quux job",
        ["zork"] = "quux",
        ["blip"] = "frob",
        ["alpha"] = "gamma",
        ["beta"] = "delta",
        ["omega"] = "sigma",
        ["gnome"] = "elf",
        ["troll"] = "orc",
    };

    private static readonly Regex Named = new("(?<![A-Za-z0-9-])(Zork job|zork|blip|alpha|beta|omega|gnome|troll)(?![A-Za-z0-9-])");

    private static string Sample(string name) => WorkflowExportTests.Export(Path.Combine(SourceTree.Root, "samples", "features", name + ".workflow.yaml"));

    internal static string Fixture() => File.ReadAllText(Path.Combine(Fixtures, "cards-zork.json"));

    private static ViewerPage Open(string export, string type, string state)
    {
        var doc = JsonNode.Parse(export)!;
        if (doc["glossary"]!.AsArray().Count == 0) doc["glossary"] = JsonNode.Parse(Glossary.Value);
        var page = ViewerPage.Boot($"?url=x.json&type={type}&state={state}", p => p.Route("x.json", doc.ToJsonString()));
        page.WorkflowShown(doc["workflow"]!["id"]!.GetValue<string>());
        page.Run(Reader);
        return page;
    }

    private static string Json(ViewerPage page, string expression) => page.Eval($"JSON.stringify({expression})").GetString()!;

    private static string[] Strings(ViewerPage page, string expression) => [.. page.Eval(expression).EnumerateArray().Select(e => e.GetString()!)];

    private static void Press(ViewerPage page, string trigger) => page.Run($"ui.one(ui.card('{trigger}'), 'move-pick').click();");

    private static JsonObject Move(string trigger, string roles = "dev", string? to = null)
    {
        var move = new JsonObject { ["trigger"] = trigger, ["roles"] = new JsonArray([.. roles.Split(' ').Select(r => (JsonNode)r)]) };
        if (to is not null) move["to"] = to;
        return move;
    }

    private static JsonObject State(string name, params JsonObject[] moves) =>
        new() { ["name"] = name, ["terminal"] = moves.Length == 0, ["moves"] = new JsonArray([.. moves]) };

    private static JsonObject Type(string name, params JsonObject[] states) =>
        new() { ["name"] = name, ["initial"] = states[0]["name"]!.GetValue<string>(), ["fileScope"] = false, ["states"] = new JsonArray([.. states]) };

    private static JsonArray Calls(string json) => JsonNode.Parse(json)!.AsArray();

    // An export with roles dev, qa and ba around the given types.
    private static JsonObject Export(params JsonObject[] types)
    {
        var doc = JsonNode.Parse(Fixture())!.AsObject();
        doc["roles"] = new JsonArray("dev", "qa", "ba");
        doc["types"] = new JsonArray([.. types]);
        doc["topTypes"] = new JsonArray();
        doc["creators"] = new JsonArray();
        doc["steps"] = new JsonArray(new JsonObject { ["name"] = "open-worktree", ["description"] = "Opens a worktree." });
        return doc;
    }

    // CD-1
    [Fact]
    public void Each_condition_of_a_shipped_move_is_its_own_sentence_row()
    {
        var export = Sample("06-guards-and-output");
        var guarded = JsonNode.Parse(export)!["types"]!.AsArray()
            .SelectMany(t => t!["states"]!.AsArray().SelectMany(s => s!["moves"]!.AsArray()
                .Where(m => m!["guards"] is not null)
                .Select(m => (Type: t["name"]!.GetValue<string>(), State: s["name"]!.GetValue<string>(), Trigger: m!["trigger"]!.GetValue<string>()))))
            .ToList();
        guarded.ShouldNotBeEmpty();

        foreach (var (type, state, trigger) in guarded)
        {
            var page = Open(export, type, state);
            page.Run("globalThis.wf = AwExport.parse(__net.routes['x.json'].body, 'x').workflow;");
            var expected = Strings(page, $$"""
                (() => { const t = wf.types.find(t => t.name === '{{type}}'); const m = t.states.find(s => s.name === '{{state}}').moves.find(m => m.trigger === '{{trigger}}');
                  return AwWords.conditions(wf, t.name, m).map(c => c.pieces.map(p => p.text ?? p.state ?? p.role ?? AwDetail.typeText(wf, p.type)).join('')); })()
                """);
            var shown = Strings(page, $"[...(ui.rows('{trigger}').When || []), ...(ui.rows('{trigger}').If || [])]");

            shown.Order(StringComparer.Ordinal).ShouldBe(expected.Order(StringComparer.Ordinal));
            shown.ShouldAllBe(row => !row.Contains("==") && !row.Contains("lease-") && !row.Contains("no-unresolved"));
        }
    }

    // CD-2
    [Fact]
    public void A_condition_without_wording_is_listed_by_name()
    {
        var move = Move("go", to: "done");
        move["guards"] = Calls("""
            [{"name":"parent-in","inputs":{"states":["done"]}},{"name":"frobnicate","inputs":{"x":1}},
             {"name":"compare","inputs":{"left":"$item.priority","op":"==","right":1}},
             {"name":"compare","inputs":{"left":"$output.outcome","op":"==","right":"clean"}}]
            """);
        var page = Open(Export(Type("t", State("a", move), State("done"))).ToJsonString(), "t", "a");

        Json(page, "ui.rows('go')").ShouldBe("""{"When":["The submitted outcome is clean"],"If":["The parent is done","frobnicate","compare"]}""");
    }

    // CD-3
    [Fact]
    public void A_step_is_its_name_and_a_plain_phrase()
    {
        var move = Move("go", to: "done");
        move["before"] = Calls("""[{"name":"open-worktree"}]""");
        move["do"] = Calls("""[{"name":"lease-release"}]""");
        move["after"] = Calls("""[{"name":"lint"}]""");
        var page = Open(Export(Type("t", State("a", move), State("done"))).ToJsonString(), "t", "a");

        page.Eval("ui.rows('go').Before[0]").GetString().ShouldBe("open-worktree \u2014 Opens a worktree.");
        page.Eval("ui.rows('go').Do[0]").GetString().ShouldBe("lease-release \u2014 releases the claim");
        page.Eval("ui.rows('go').After[0]").GetString().ShouldBe("lint");
    }

    // CD-4
    [Fact]
    public void An_effect_says_what_changes_on_which_items()
    {
        var move = Move("go", to: "done");
        move["do"] = Calls("""[{"name":"emit-effect","inputs":{"target":"children","types":["kid"],"states":["waiting"],"fire":"wake"}}]""");
        var kid = Type("kid", State("waiting", Move("wake", "system", "over")), State("over"));
        kid["display"] = "Child item";
        var page = Open(Export(Type("t", State("a", move), State("done")), kid).ToJsonString(), "t", "a");

        Strings(page, "ui.rows('go').Changes").ShouldBe(["Runs \"wake\" on items underneath (Child item kid) in waiting"]);
        Strings(page, "ui.texts(ui.card('go'), 'type-name')").ShouldBe(["Child item kid"]);
    }

    // CD-5
    [Fact]
    public void A_system_move_names_its_event_and_links_the_moves_that_set_it_off()
    {
        const string sender = "Zork job zork \u00B7 alpha \u00B7 zap";
        var page = Open(Fixture(), "zork", "beta");

        Strings(page, "ui.rows('effect').On").ShouldBe(["Runs when another move's effect reaches this item", sender]);
        Strings(page, "ui.rows('sweep').On").ShouldBe(["no automatic trigger"]);
        Strings(page, "ui.rows('zip').On").ShouldBe([sender]);
        Strings(page, "ui.rows('expire').On").ShouldBe(["Runs when the claim expires"]);
        page.Eval("ui.rows('drop').On === undefined").GetBoolean().ShouldBeTrue();

        page.Run("ui.all(ui.card('effect'), n => n.classList.contains('link'))[0].click();");

        page.Text("title").ShouldBe("alpha");
        Strings(page, "ui.cards().filter(c => c.classList.contains('sel')).map(c => ui.one(c, 'trigger').textContent)").ShouldBe(["zap"]);
    }

    // Two moves of one trigger send the same thing at different items; only the second reaches the item whose move carries the link.
    [Theory]
    [InlineData("effect-fire", """{"target":"children","types":["other"],"fire":"wake"}""", """{"target":"children","types":["kid"],"fire":"wake"}""")]
    [InlineData("effect-fire", """{"target":"children","types":["kid"],"states":["over"],"fire":"wake"}""", """{"target":"children","types":["kid"],"states":["waiting"],"fire":"wake"}""")]
    [InlineData("effect", """{"target":"children","types":["other"],"set":{"priority":1}}""", """{"target":"children","types":["kid"],"set":{"priority":1}}""")]
    public void A_sender_link_opens_the_move_whose_effect_reaches_the_item(string on, string elsewhere, string here)
    {
        static JsonObject Sends(string inputs, string child)
        {
            var move = Move("go");
            move["do"] = Calls($$"""[{"name":"emit-effect","inputs":{{inputs}}}]""");
            move["output"] = new JsonObject { ["files"] = new JsonArray(child) };
            return move;
        }

        var reached = Move("reached", "system", "over");
        reached["on"] = on;
        if (on == "effect-fire") reached["fires"] = "wake";
        var export = Export(
            Type("t", State("a", Sends(elsewhere, "other"), Sends(here, "kid")), State("done")),
            Type("kid", State("waiting", reached), State("over")),
            Type("other", State("waiting"), State("over")));
        var page = Open(export.ToJsonString(), "kid", "waiting");

        page.Run("ui.all(ui.card('reached'), n => n.classList.contains('link'))[0].click();");

        Strings(page, "ui.cards().filter(c => c.classList.contains('sel')).map(c => c.attrs['data-move'])").ShouldBe(["1"]);
    }

    [Fact]
    public void A_sender_link_opens_the_move_that_sets_the_other_off_among_moves_of_one_trigger()
    {
        static JsonObject Fired(string doCalls, string fires)
        {
            var move = Move("effect-fire", "system", "shut");
            move["on"] = "effect-fire";
            move["fires"] = fires;
            move["do"] = Calls(doCalls);
            return move;
        }

        var export = Export(Type("t", State("open",
            Fired("""[{"name":"transition"}]""", "start"),
            Fired("""[{"name":"emit-effect","inputs":{"target":"self","fire":"other"}}]""", "again"),
            Fired("""[{"name":"emit-effect","inputs":{"target":"self","fire":"zip"}}]""", "more"),
            Move("zip", "system", "shut")), State("shut")));
        var page = Open(export.ToJsonString(), "t", "open");

        page.Run("ui.all(ui.card('zip'), n => n.classList.contains('link'))[0].click();");

        Strings(page, "ui.cards().filter(c => c.classList.contains('sel')).map(c => String(c.textContent.includes('zip')))").ShouldBe(["true"]);
    }

    // CD-6
    [Fact]
    public void Explanations_are_shown_without_hovering()
    {
        var beta = Open(Fixture(), "zork", "beta");

        Strings(beta, "ui.intro()").ShouldBe(["Waits for word."]);
        beta.Eval("ui.explain('drop')").GetString().ShouldBe("Gives the job up.");
        beta.Eval("ui.explain('sweep')").GetString().ShouldBe("The system moves the item to omega.");
        beta.Text("type-description").ShouldBe("A made-up job.");
        beta.Hidden("type-description").ShouldBeFalse();
        Press(beta, "drop");
        beta.Eval("ui.all(ui.card('drop'), n => n.textContent === 'Gives the job up.' && n.tag === 'p').length").GetInt32().ShouldBe(1);

        var alpha = Open(Fixture(), "zork", "alpha");
        Strings(alpha, "ui.intro()").ShouldBe(["Worked by \u25CF gnome. Moves lead to beta or omega."]);
        alpha.Eval("ui.explain('claim')").GetString().ShouldBe("\u25CF gnome claims the item.");
        alpha.Eval("ui.explain('hand')").GetString().ShouldBe("Whoever holds the item moves the item to beta.");

        var blip = Open(Fixture(), "blip", "beta");
        blip.Hidden("type-description").ShouldBeTrue();
        blip.Text("type-description").ShouldBeEmpty();
    }

    // CD-7
    [Fact]
    public void A_display_name_carries_the_identifier_in_small_text_at_every_site()
    {
        const string named = "Research (spike) spike";
        var file = Move("file", to: "done");
        file["output"] = new JsonObject { ["files"] = new JsonArray("spike") };
        var spike = Type("spike", State("a", Move("go", to: "done")), State("done"));
        spike["display"] = "Research (spike)";
        var export = Export(Type("task", State("a", file), State("done")), spike).ToJsonString();

        var page = Open(export, "spike", "a");

        Strings(page, "ui.tabs('tabs')").ShouldBe(["All types", "task"]);
        Strings(page, "ui.tabs('family')").ShouldBe([named]);
        page.Text("subtitle").ShouldBe($"Type {named} \u00B7 Initial");
        page.Text("overview").ShouldBe("Filed under task \u00B7 Starts in a");
        Strings(page, "ui.all(document.getElementById('family'), n => n.tag === 'small').map(n => n.textContent)").ShouldBe(["spike"]);
        page.Eval("ui.all(document.getElementById('tabs'), n => n.tag === 'small').length").GetInt32().ShouldBe(0);

        var task = Open(export, "task", "a");
        Press(task, "file");
        Strings(task, "ui.texts(ui.one(ui.card('file'), 'body'), 'type-name')").ShouldBe([named]);
    }

    // CD-8
    [Fact]
    public void Who_may_move_is_said_in_words_or_as_styled_roles()
    {
        var held = Move("held", "dev qa", "done");
        held["guards"] = Calls("""[{"name":"lease-claimed-by"}]""");
        var export = Export(Type("t", State("a", Move("any", "dev qa ba", "done"), held, Move("two", "dev qa", "done")), State("done")));
        export["creators"] = JsonNode.Parse("""[{"type":"t","roles":["dev","qa","ba"]}]""");
        var page = Open(export.ToJsonString(), "t", "a");
        string[] devAndQa = ["\u25CF dev|role-c0", "\u25A0 qa|role-c1"];

        page.Eval("ui.by('any')").GetString().ShouldBe("any role");
        page.Eval("ui.by('held')").GetString().ShouldBe("whoever holds the item");
        Strings(page, "ui.chips(ui.one(ui.card('two'), 'by'))").ShouldBe(devAndQa);
        page.Text("overview").ShouldBe("Created by any role \u00B7 Starts in a");
        Strings(page, "ui.chips(document.getElementById('wf-roles')).map(c => c.split('|')[1])").ShouldBe(["role-c0", "role-c1", "role-c2"]);

        export["creators"] = JsonNode.Parse("""[{"type":"t","roles":["dev","qa"]}]""");
        var named = Open(export.ToJsonString(), "t", "a");
        Strings(named, "ui.chips(document.getElementById('overview'))").ShouldBe(devAndQa);

        page.Run("globalThis.who = (roles, guards) => AwDetail.roleWords({ roles: ['dev', 'qa', 'ba'] }, 't', { roles, calls: { guards } });");
        Json(page, "who(['dev', 'qa', 'ba'], [])").ShouldBe("""{"roles":["dev","qa","ba"],"phrase":"any role"}""");
        Json(page, "who(['dev', 'qa'], [{ name: 'lease-claimed-by' }])").ShouldBe("""{"roles":["dev","qa"],"phrase":"whoever holds the item"}""");
        Json(page, "who(['dev', 'qa'], [])").ShouldBe("""{"roles":["dev","qa"]}""");
    }

    // CD-9
    [Fact]
    public void The_selected_state_lists_its_labels_workers_and_closed_records()
    {
        var claim = Move("claim");
        claim["claim"] = new JsonObject { ["lease"] = "PT1H" };
        claim["do"] = Calls("""[{"name":"lease-take"}]""");
        var resolve = Move("resolve", to: "done");
        resolve["do"] = Calls("""[{"name":"resolve-activities","inputs":{"kind":"dev-note"}}]""");
        var story = Type("story", State("merging", claim, resolve), State("done"));
        story["derived"] = JsonNode.Parse("""
            [{"name":"blocked","when":[{"children":["flag"],"any-in":["open"],"min":1}]},
             {"name":"merging","state":"merging","when":[{"lease":"held"}]},
             {"name":"landed","when":[{"activity":"merge","outcome":"clean"},{"lease":"free"}]},
             {"name":"elsewhere","state":"done","when":[{"lease":"held"}]}]
            """);
        var page = Open(Export(story, Type("flag", State("open", Move("close", to: "shut")), State("shut"))).ToJsonString(), "story", "merging");

        Strings(page, "ui.labelRows()").ShouldBe(
        [
            "blocked: Some flag is open (at least 1)",
            "merging: The claim is held",
            "landed: The last merge record's outcome is clean and No one holds the claim",
        ]);
        page.Eval("ui.fields()['Worked by']").GetString().ShouldBe("\u25CF dev");
        page.Eval("ui.fields().Closes").GetString().ShouldBe("dev-note");
    }

    // CD-10
    [Fact]
    public void Cards_come_in_reading_order()
    {
        var claim = Move("claim");
        claim["claim"] = new JsonObject { ["lease"] = "PT1H" };
        static JsonObject[] Universal() => [Move("release"), Move("cancelled", to: "cancelled")];
        var review = State("in-review",
            [.. Universal(), Move("note"), Move("changes-requested", to: "in-progress"), Move("escalated", to: "awaiting-decision"), Move("approved", to: "done"), claim]);
        var type = Type("t",
            State("a", [.. Universal(), Move("start", to: "in-review")]),
            State("in-progress", [.. Universal(), Move("submit", to: "in-review")]),
            review,
            State("awaiting-decision", Universal()),
            State("done"), State("cancelled"));
        var page = Open(Export(type).ToJsonString(), "t", "in-review");

        Strings(page, "document.getElementById('guide').kids.map(n => n.tag === 'h4' ? n.textContent : n.attrs['data-move'] === undefined ? '' : ui.one(n, 'trigger').textContent).filter(Boolean)")
            .ShouldBe(["Moves", "claim", "approved", "changes-requested", "escalated", "note", "From any open state", "cancelled", "release"]);
    }

    // CD-12
    [Fact]
    public void A_closed_card_marks_the_end_or_names_the_edited_parts()
    {
        var page = Open(Fixture(), "zork", "alpha");

        Strings(page, "ui.marks('close')").ShouldBe(["End"]);
        Strings(page, "ui.marks('note')").ShouldBe(["Edits title, notes"]);
        Strings(page, "ui.marks('zap')").ShouldBeEmpty();
    }

    [Fact]
    public void Every_row_label_is_a_glossary_term()
    {
        var terms = JsonNode.Parse(Glossary.Value)!.AsArray().Select(t => t!["term"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var labels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var state in new[] { "alpha", "beta" })
        {
            var page = Open(Fixture(), "zork", state);
            foreach (var trigger in Strings(page, "ui.triggers()"))
            {
                Press(page, trigger);
                labels.UnionWith(Strings(page, "ui.rowLabels()"));
            }
        }

        labels.Where(label => !terms.Contains(label)).ShouldBeEmpty();
        labels.ShouldBeSubsetOf(terms);
        foreach (var expected in new[] { "On", "When", "If", "Before", "Do", "After", "Changes", "Lease", "Worked by", "Labels", "Closes", "End", "Edits" })
            labels.ShouldContain(expected);
    }

    // CD-11
    [Fact]
    public void Workflow_words_on_the_page_come_only_from_the_export()
    {
        var first = Walk(Fixture());
        var second = Walk(Renamed(Fixture()));
        var probe = new Regex("(?<![A-Za-z0-9-])(story|spike|analyst|architect|qa|dev|backlog|architected|in-review|test-planned)(?![A-Za-z0-9-])", RegexOptions.IgnoreCase);

        second.Select(l => l.Text).ShouldBe(first.Select(l => Renamed(l.Text)));
        first.Where(l => !l.InName && Named.IsMatch(l.Text) && !l.Text.Contains("made-up")).Select(l => l.Text).Distinct().ShouldBeEmpty();
        first.Where(l => probe.IsMatch(l.Text)).Select(l => l.Text).ShouldBeEmpty();
    }

    // CD-11
    [Fact]
    public void Markup_in_an_export_string_is_shown_as_typed()
    {
        var type = Type("t", State("a", Move("go", to: "done")), State("done"));
        type["display"] = "<b>Z</b>";
        type["states"]![0]!["description"] = Markup;
        var page = Open(Export(type).ToJsonString(), "t", "a");

        Strings(page, "ui.intro()").ShouldBe([Markup]);
        Strings(page, "ui.tabs('tabs')").ShouldBe(["All types", "<b>Z</b> t"]);
        page.Eval("ui.all(document.getElementById('view'), n => n.tag === 'img').length").GetInt32().ShouldBe(0);
    }

    internal static string Renamed(string text) => Named.Replace(text, m => Renames[m.Value]);

    // Every state of every type selected and every card opened: each piece of text outside the map and the source.
    private static List<(string Text, bool InName)> Walk(string export)
    {
        var result = new List<(string, bool)>();
        foreach (var type in JsonNode.Parse(export)!["types"]!.AsArray())
        {
            foreach (var state in type!["states"]!.AsArray())
            {
                var page = Open(export, type["name"]!.GetValue<string>(), state!["name"]!.GetValue<string>());
                foreach (var trigger in Strings(page, "ui.triggers()").Prepend(string.Empty))
                {
                    if (trigger.Length > 0) Press(page, trigger);
                    result.AddRange(page.Eval("ui.leaves(['wf-roles', 'tabs', 'family', 'overview', 'type-description', 'title', 'subtitle', 'guide'])")
                        .EnumerateArray().Select(e => (e.GetProperty("text").GetString()!, e.GetProperty("named").GetBoolean())));
                }
            }
        }

        return result;
    }
}
