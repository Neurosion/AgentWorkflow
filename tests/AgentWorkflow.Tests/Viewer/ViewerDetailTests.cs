using System.Text.Json;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Flows;
using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// viewer/viewer-detail.js run in Jint: type families, overview line, part chips and users, source spans, glossary terms, file names.
public sealed class ViewerDetailTests
{
    private const string Hostile = "<img src=x onerror=alert(1)>";

    private static readonly string Fixtures = Path.Combine(SourceTree.Root, "tests", "fixtures", "workflow-viewer");
    private static readonly string DogfoodPath = Path.Combine(SourceTree.Root, "samples", "agentworkflow.dogfood.workflow.yaml");

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(Fixtures, name));

    // A raw export fixture, parsed the way the page parses it.
    private static JsHost Loaded(string exportText)
    {
        var host = new JsHost("export-model.js", "viewer-detail.js");
        host.Run($"globalThis.r = AwExport.parse({JsHost.Literal(exportText)}, 'x.json'); if (!r.ok) throw new Error(r.error.problem); globalThis.w = r.workflow;");
        return host;
    }

    private static string[] Strings(JsonElement array) => [.. array.EnumerateArray().Select(e => e.GetString()!)];

    private static string[] Sorted(JsonElement array) => [.. Strings(array).Order(StringComparer.Ordinal)];

    private static string Joined(JsonElement pieces) => string.Concat(pieces.EnumerateArray().Select(p => p.GetProperty("text").GetString()));

    // D1
    [Fact]
    public void Families_put_top_types_then_unfiled_types_first_and_list_what_each_files()
    {
        var dogfood = Loaded(WorkflowExportTests.Export(DogfoodPath));
        var families = Loaded(Fixture("detail-families.json"));

        var first = Strings(dogfood.Eval("AwDetail.families(w).first"));
        var top = Strings(dogfood.Eval("w.topTypes"));
        var filed = Strings(dogfood.Eval("w.types.filter(t => !w.topTypes.includes(t.name) && !w.types.some(o => o.name !== t.name && o.states.some(s => s.moves.some(m => m.files.includes(t.name))))).map(t => t.name)"));
        first.ShouldBe(top.Concat(filed).Distinct().ToArray());
        var story = Strings(dogfood.Eval("AwDetail.families(w).under.story"));
        story.ShouldContain("task");
        story.ShouldNotContain("story");
        story.Intersect(top).ShouldBeEmpty();

        Strings(families.Eval("AwDetail.families(w).first")).ShouldBe(["epic", "side", "orphan"]);
        Strings(families.Eval("AwDetail.families(w).under.epic")).ShouldBe(["story", "task", "review"]);
        families.Eval("AwDetail.families(w).under.side").GetArrayLength().ShouldBe(0);
        families.Eval("AwDetail.families(w).under.orphan").GetArrayLength().ShouldBe(0);

        var noTop = Loaded(Fixture("detail-no-top.json"));
        Strings(noTop.Eval("AwDetail.families(w).first")).ShouldBe(["epic", "orphan"]);
        Strings(noTop.Eval("AwDetail.families(w).under.epic")).ShouldBe(["story", "task", "review", "side"]);
    }

    // D2
    [Fact]
    public void Families_end_on_a_loop_of_types_and_list_each_type_once()
    {
        var host = Loaded(Fixture("detail-cycle.json"));

        var first = Strings(host.Eval("AwDetail.families(w).first"));
        var under = Strings(host.Eval("AwDetail.families(w).under[AwDetail.families(w).first[0]]"));

        first.ShouldBe(["a"]);
        under.ShouldBe(["b"]);
    }

    // D3
    [Fact]
    public void Overview_names_creators_parents_and_start_with_their_terms_and_leaves_out_empty_parts()
    {
        var host = Loaded(Fixture("detail-overview.json"));

        Joined(host.Eval("AwDetail.overview(w, 'task')")).ShouldBe("Filed under story \u00B7 Starts in todo");
        Joined(host.Eval("AwDetail.overview(w, 'story')")).ShouldBe("Created by x, y \u00B7 also filed under epic \u00B7 Starts in backlog");
        Joined(host.Eval("AwDetail.overview(w, 'epic')")).ShouldBe("Created by x \u00B7 Starts in open");
        Joined(host.Eval("AwDetail.overview(w, 'plain')")).ShouldBe("Starts in first");
        Strings(host.Eval("AwDetail.overview(w, 'story').filter(p => p.term).map(p => p.term)")).ShouldBe(["Created by", "Starts in"]);
        Strings(host.Eval("AwDetail.overview(w, 'task').filter(p => p.term).map(p => p.text)")).ShouldBe(["Filed under", "Starts in"]);
        Strings(host.Eval("AwDetail.overview(w, 'story').filter(p => p.term).map(p => p.text)")).ShouldBe(["Created by", "Starts in"]);
    }

    // D4
    [Fact]
    public void Chips_list_reads_parent_reads_and_writes_with_optional_for_fields_that_are_not_required()
    {
        var host = Loaded(Fixture("detail-chips.json"));

        host.Eval("AwDetail.chips(w, 'card', 'a')").GetRawText().ShouldBe(
            """{"reads":[{"part":"brief","optional":false},{"part":"description","optional":false}],"parentReads":[{"part":"goal","optional":false}],"writes":[{"part":"description","optional":false},{"part":"notes","optional":true}]}""");
        // one required field among the fields bound to a part makes the part required
        host.Eval("AwDetail.chips(w, 'card', 'b').writes").GetRawText().ShouldBe("""[{"part":"notes","optional":false}]""");
        host.Eval("AwDetail.chips(w, 'card', 'c')").GetRawText().ShouldBe("""{"reads":[],"parentReads":[],"writes":[]}""");
        host.Eval("AwDetail.chips(w, 'card', 'nope')").GetRawText().ShouldBe("""{"reads":[],"parentReads":[],"writes":[]}""");
    }

    // D5
    [Fact]
    public void Part_users_are_exactly_the_states_that_read_or_bind_the_part()
    {
        var host = Loaded(Fixture("detail-chips.json"));

        Sorted(host.Eval("[...AwDetail.partUsers(w, 'description')]")).ShouldBe(["card/a"]);
        Sorted(host.Eval("[...AwDetail.partUsers(w, 'notes')]")).ShouldBe(["card/a", "card/b"]);
        Sorted(host.Eval("[...AwDetail.partUsers(w, 'goal')]")).ShouldBe(["card/a", "other/o"]);
        Sorted(host.Eval("[...AwDetail.partUsers(w, 'brief')]")).ShouldBe(["card/a"]);
        host.Eval("[...AwDetail.partUsers(w, 'unused')]").GetArrayLength().ShouldBe(0);
    }

    // D6
    [Fact]
    public void Spans_mark_the_trigger_block_or_the_shared_entry_and_nothing_for_flow_style_or_missing_moves()
    {
        var source = File.ReadAllText(DogfoodPath).ReplaceLineEndings("\n");
        var lines = source.Split('\n');
        var host = new JsHost("export-model.js", "viewer-detail.js");
        host.Run($"globalThis.src = {JsHost.Literal(source)};");

        var drafted = host.Eval("AwDetail.spans(src, 'story', 'backlog', 'drafted')");

        drafted.GetArrayLength().ShouldBe(1);
        var from = drafted[0].GetProperty("from").GetInt32();
        var to = drafted[0].GetProperty("to").GetInt32();
        lines[from].ShouldBe("          drafted:");
        lines[to - 1].ShouldBe("            description: \"The business analyst submits the definition for review.\"");
        lines[to].ShouldStartWith("          # Small work");
        // the same trigger name in another type is another block
        var other = host.Eval("AwDetail.spans(src, 'task', 'backlog', 'drafted')");
        other.GetArrayLength().ShouldBe(0);

        // only a shared entry of the type holds the trigger: the whole entry
        var shared = host.Eval("AwDetail.spans(src, 'story', 'backlog', 'tags-added')");
        shared.GetArrayLength().ShouldBe(1);
        lines[shared[0].GetProperty("from").GetInt32()].ShouldBe("      - in: [non-terminal, terminal]");
        lines[shared[0].GetProperty("to").GetInt32() - 1].ShouldBe("          tags-removed:");

        host.Eval("AwDetail.spans(src, 'story', 'backlog', 'no-such-move')").GetArrayLength().ShouldBe(0);
        host.Eval("AwDetail.spans(src, 'nope', 'backlog', 'drafted')").GetArrayLength().ShouldBe(0);
        host.Eval("AwDetail.spans('', 'story', 'backlog', 'drafted')").GetArrayLength().ShouldBe(0);
        host.Eval("AwDetail.spans('{types: {story: {states: {backlog: {actions: {drafted: {}}}}}}}', 'story', 'backlog', 'drafted')").GetArrayLength().ShouldBe(0);
        // CRLF text finds the same lines
        host.Eval("AwDetail.spans(src.split('\\n').join('\\r\\n'), 'story', 'backlog', 'drafted')").GetRawText().ShouldBe(drafted.GetRawText());
    }

    // D7
    [Fact]
    public void Term_lookup_matches_the_label_exactly()
    {
        var host = Loaded(Fixture("detail-overview.json"));

        host.Eval("AwDetail.termOf(w, 'When')").GetString().ShouldBe("The submitted value that picks this move.");
        host.Eval("AwDetail.termOf(w, 'when')").ValueKind.ShouldBe(JsonValueKind.Null);
        host.Eval("AwDetail.termOf(w, 'When ')").ValueKind.ShouldBe(JsonValueKind.Null);
        host.Eval("AwDetail.termOf(w, 'Foo')").ValueKind.ShouldBe(JsonValueKind.Null);
        host.Eval("AwDetail.termOf(w, '__proto__')").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    // D8
    [Fact]
    public void Image_name_replaces_the_last_extension_with_png()
    {
        var host = new JsHost("export-model.js", "viewer-detail.js");

        host.Eval("AwDetail.imageName('default.workflow.yaml')").GetString().ShouldBe("default.workflow.png");
        host.Eval("AwDetail.imageName('kanban')").GetString().ShouldBe("kanban.png");
        host.Eval("AwDetail.imageName('a.b.c')").GetString().ShouldBe("a.b.png");
        host.Eval("AwDetail.imageName('../x.yaml')").GetString().ShouldBe("x.png");
    }

    // D9
    [Fact]
    public void Markup_in_names_and_source_comes_back_unchanged()
    {
        var host = Loaded(Fixture("detail-hostile.json"));

        Joined(host.Eval($"AwDetail.overview(w, {JsHost.Literal(Hostile)})")).ShouldBe($"Created by {Hostile} \u00B7 Starts in s");
        Strings(host.Eval("AwDetail.families(w).first")).ShouldBe([Hostile]);
        host.Eval($"AwDetail.spans(w.source, {JsHost.Literal(Hostile)}, 's', {JsHost.Literal(Hostile)})").GetArrayLength().ShouldBe(0);
        host.Eval("AwDetail.sourceDownload(w.sourceFile, w.source).text").GetString().ShouldBe($"{Hostile}\n</script>\n{{{{x}}}}\n");
    }

    // D10
    [Fact]
    public void Source_download_names_the_file_by_base_name_and_keeps_the_text_exactly()
    {
        var host = new JsHost("export-model.js", "viewer-detail.js");
        var text = "id: a\r\n\u00E9\u4E2D \uD83D\uDE00\n\n";
        host.Run($"globalThis.t = {JsHost.Literal(text)};");

        host.Eval("AwDetail.sourceDownload('default.workflow.yaml', t).name").GetString().ShouldBe("default.workflow.yaml");
        host.Eval("AwDetail.sourceDownload('../x.yaml', t).name").GetString().ShouldBe("x.yaml");
        host.Eval("AwDetail.sourceDownload('a\\\\b\\\\x.yaml', t).name").GetString().ShouldBe("x.yaml");
        host.Eval("AwDetail.sourceDownload('x.yaml', t).text").GetString().ShouldBe(text);
        host.Eval("AwDetail.sourceDownload('x.yaml', '').text").GetString().ShouldBe("");
    }
}
