using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Viewer;
using Shouldly;

namespace AgentWorkflow.Tests.Docs;

// docs/workflow-viewer.md: how to open, load and share a workflow, the fixed error messages, and the warning about shared links.
public sealed class WorkflowViewerDocsTests
{
    private const string SharedText = "A picked file has no web address to share. Host the file and load it by address to share the view.";

    private const string FormatVersionMessage = "not a workflow export: formatVersion must be the number 2.";
    private const string CapRowKey = "too many states: <n> (this viewer shows at most 1000).";

    private static string Read(string relative) => File.ReadAllText(Path.Combine(SourceTree.Root, relative)).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string Guide => Read("docs/workflow-viewer.md");

    // The text under one "## " heading, up to the next one.
    private static string Section(string markdown, string heading)
    {
        var match = Regex.Match(markdown, $@"^## {Regex.Escape(heading)}\n(?<body>.*?)(?=^## |\z)", RegexOptions.Multiline | RegexOptions.Singleline);
        match.Success.ShouldBeTrue($"section '{heading}'");
        return match.Groups["body"].Value;
    }

    // TC40
    [Fact]
    public void Guide_covers_open_from_disk_pick_drop_and_address_box_and_the_export_page_links_it()
    {
        var guide = Guide;

        guide.ShouldContain("`viewer/index.html`");
        guide.ShouldContain("**Pick a file.**");
        guide.ShouldContain("**Drop a file.**");
        guide.ShouldContain("**Enter an address.**");
        guide.ShouldContain("--out");
        Section(Read("docs/workflow-export.md"), "See also").ShouldContain("(workflow-viewer.md)");
    }

    // US-499 TC19
    [Fact]
    public void Guide_says_each_move_name_is_labelled_on_its_own_apart_from_other_labels()
    {
        Guide.ShouldContain("Each move name on a state line is labelled on its own, placed apart from the other labels");
    }

    // US-502 M15
    [Fact]
    public void Guide_lists_motion_its_bound_and_reduced_motion()
    {
        var motion = Section(Guide, "Motion");

        motion.ShouldContain("under half a second");
        motion.ShouldContain("**State change.**");
        motion.ShouldContain("detail panel");
        motion.ShouldContain("configuration panel");
        motion.ShouldContain("**Action unfold.**");
        motion.ShouldContain("**Fades.**");
        motion.ShouldContain("dimming");
        motion.ShouldContain("prefers-reduced-motion: reduce");
        motion.ShouldContain("all of the above stop");
    }

    // US-517 C15
    [Fact]
    public void Guide_says_what_a_linked_view_hides_and_when_the_load_controls_return()
    {
        var open = Section(Guide, "Open the viewer");
        open.ShouldContain("With `url` only the workflow shows: there is no `Open file`, address box or `Load`.");
        open.ShouldContain("Without `url` you can pick a file, drop one or enter an address.");

        var load = Section(Guide, "Load a workflow");
        load.ShouldContain("Dropping a file on a linked view does nothing.");
        load.ShouldContain("Reloading the page after a load by address opens the linked view, without the load controls.");

        Section(Guide, "Controls").ShouldContain("Not shown when the viewer address holds `url`, unless that load fails.");
        Section(Guide, "When a load fails").ShouldContain("When the address came from `url`, the load controls come back so you can load something else.");
    }

    // US-518 D1
    [Fact]
    public void Viewer_page_and_getting_started_show_aw_view()
    {
        var view = Section(Guide, "View a definition file");
        foreach (var text in new[] { "aw view --file samples/kanban.workflow.yaml", "`--no-open`", "`--commands`", "`--repo-root`", "loopback", "Ctrl+C" })
        {
            view.ShouldContain(text);
        }

        Read("docs/getting-started.md").ShouldContain("```sh\naw view --file workflows/default.workflow.yaml\n```");
    }

    // US-519 DOC-1
    [Fact]
    public void Guide_describes_display_names_the_how_page_key_opening_explanation_relations_state_facts_move_order_and_source_links()
    {
        (string Heading, string[] Texts)[] sections =
        [
            ("Display names", ["`display:`", "identifier in small text", "`Display name (identifier)`", "identifier alone", "(workflow-reference.md#types)"]),
            ("How workflows work page", ["`How workflows work`", "`how.html`", "same for every workflow", "guards, before, state change and do, effects, after"]),
            ("Key", ["`Key`", "every glossary term and every diagram symbol"]),
            ("Opening explanation", ["`#` comment block", "shown above the tabs", "shows nothing there"]),
            ("Type relations", ["`Creates`, `Runs` and `Checks`", "`Created from`, `Run from` and `Checked from`", "opens that move", "`No links to other types.`"]),
            ("State facts", ["description in the definition", "`Worked by`", "`Labels`", "`Closes`"]),
            ("Move order", ["1. Claim moves.", "2. The main forward move", "3. Other moves that change the state.", "4. Moves that stay in the state."]),
            ("The details pane", ["`any role`", "`whoever holds the item`", "`Changes`", "`End`", "`Edits`", "(workflow-reference.md#catalog)"]),
            ("The source pane", ["### Highlighted lines", "`actions > leave`", "`shared > in: non-terminal`", "Pointing at a part of a move card", "### Linked lines", "changes nothing"]),
            ("The map", ["`Runs moves on`", "hiding a line kind hides those words too"]),
        ];

        foreach (var (heading, texts) in sections)
        {
            var section = Section(Guide, heading);
            foreach (var text in texts) section.ShouldContain(text, customMessage: heading);
        }

        // The labels the guide quotes are the ones the page shows.
        var page = Read("viewer/index.html") + Read("viewer/viewer.js");
        foreach (var text in new[]
        {
            ">How workflows work<", ">Key<", "'No links to other types.'", "'Created from'", "'Run from'", "'Checked from'", "'Worked by'", "'Labels'", "'Closes'",
        })
        {
            page.ShouldContain(text);
        }
    }

    // US-528 TC1, TC3
    [Fact]
    public void Table_follows_example_yaml()
    {
        const string Table = "| Line | Meaning |";
        var section = Section(Read("docs/getting-started.md"), "1. Save the workflow");
        var example = Regex.Match(section, @"^```yaml\n.*?^```\n", RegexOptions.Multiline | RegexOptions.Singleline);
        example.Success.ShouldBeTrue("example YAML block");

        section[(example.Index + example.Length)..section.IndexOf(Table, StringComparison.Ordinal)].ShouldBeNullOrWhiteSpace();

        var tableEnd = section.IndexOf("\n\n", section.IndexOf(Table, StringComparison.Ordinal), StringComparison.Ordinal);
        string[] steps =
        [
            "Copy the schema the workflow names from the clone:",
            "aw validate-workflow --file workflows/default.workflow.yaml",
            "aw view --file",
        ];
        var positions = steps.Select(step =>
        {
            Regex.Count(section, Regex.Escape(step)).ShouldBe(1, step);
            return section.IndexOf(step, StringComparison.Ordinal);
        }).ToList();

        Regex.Count(section, Regex.Escape(Table)).ShouldBe(1);
        positions.ShouldAllBe(position => position > tableEnd);
        positions.ShouldBe(positions.Order());
    }

    // US-528 TC4, TC7
    [Fact]
    public void View_exit_codes_documented()
    {
        var reference = Read("docs/cli-reference.md");
        var exits = Section(reference, "view exit codes");

        reference.IndexOf("\n## view exit codes\n", StringComparison.Ordinal)
            .ShouldBeGreaterThan(reference.IndexOf("\n## Tool verb exit codes\n", StringComparison.Ordinal));
        reference.IndexOf("\n## Tool verb exit codes\n", StringComparison.Ordinal)
            .ShouldBeGreaterThan(reference.IndexOf("<!-- END GENERATED: cli-usage -->", StringComparison.Ordinal));
        Regex.Matches(exits, @"^\| (?<code>\d+) \|", RegexOptions.Multiline).Select(m => m.Groups["code"].Value).ShouldBe(["0", "1"]);

        var bullet = Section(reference, "Behavior the usage text omits").Split('\n').Single(l => l.StartsWith("- `view`:", StringComparison.Ordinal));
        bullet.ShouldContain("It takes the first free port from 5150 (20 tried), writes no files and stops on Ctrl+C.");
        bullet.ShouldContain("(#view-exit-codes)");

        Read("docs/getting-started.md").ShouldContain("\n## 1. Save the workflow\n");
    }

    // TC41
    [Fact]
    public void Guide_shows_absolute_and_relative_url_forms_type_state_copy_link_and_the_picked_file_sentence()
    {
        var guide = Guide;

        guide.ShouldContain("?url=https://example.org/kanban.json");
        guide.ShouldContain("?url=../workflows/kanban.json");
        guide.ShouldContain("&type=card&state=doing");
        guide.ShouldContain("`Copy link`");
        guide.ShouldContain(SharedText);
    }

    // TC42
    [Fact]
    public void Guide_holds_each_fixed_message_and_the_mixed_content_sentence()
    {
        var guide = Guide;
        string[] messages =
        [
            "only http and https addresses can be loaded.",
            "the address could not be fetched (offline, or the site does not allow cross-origin reads).",
            "larger than 5 MB.",
            "the content could not be read.",
            "not a workflow export: format must be agentworkflow.workflow-export.",
            "export format version 1 is not supported (this viewer reads 2). Export the workflow again with aw export-workflow.",
            "export format version 3 is not supported (this viewer reads 2).",
            FormatVersionMessage,
            CapRowKey,
            "the server answered <status> <text>.",
            "not JSON: <parser message>.",
            "types: no item types to show.",
        ];

        foreach (var message in messages) guide.ShouldContain(message);
        guide.ShouldContain("A page served over https cannot load an http address: the browser blocks it as mixed content and the viewer shows the could-not-be-fetched message.");
    }

    // TC43
    [Fact]
    public void Shared_link_warning_names_the_fetch_and_the_limits()
    {
        var section = Section(Guide, "Open shared links with care");

        section.ShouldContain("makes your browser fetch the address chosen by whoever shared the link");
        foreach (var word in new[] { "cookies", "referrer", "5 MB" }) section.ShouldContain(word);
    }

    // TC44
    [Fact]
    public void Guide_says_the_host_must_allow_cross_origin_reads_and_names_two_hosts_that_do()
    {
        var guide = Guide;

        guide.ShouldContain("must allow cross-origin reads");
        guide.ShouldContain("`raw.githubusercontent.com`");
        guide.ShouldContain("GitHub Pages");
    }

    // Both texts the guide quotes stay in step with the viewer that shows them.
    [Fact]
    public void Quoted_viewer_texts_match_the_viewer_source()
    {
        var viewer = string.Join('\n', new[] { "viewer-load.js", "export-model.js", "viewer.js" }.Select(f => Read($"viewer/{f}")));

        foreach (var text in new[]
        {
            SharedText,
            "only http and https addresses can be loaded.",
            "the address could not be fetched (offline, or the site does not allow cross-origin reads).",
            "larger than 5 MB.",
            "the content could not be read.",
            "types: no item types to show.",
            "Could not load ",
            "not a workflow export: formatVersion must be the number ",
            "too many states: ",
            " (this viewer shows at most ",
            "not in this workflow",
            "not applied",
        })
        {
            viewer.ShouldContain(text);
        }
    }

    // The table row whose first cell is the given message.
    private static string Row(string message)
    {
        var rows = Guide.Split('\n').Where(l => l.StartsWith($"| `{message}` |", StringComparison.Ordinal)).ToList();
        rows.Count.ShouldBe(1, $"row '{message}'");
        return rows[0];
    }

    // A valid export whose types hold the given numbers of states; the first state of each type is initial.
    private static string ExportWithStates(string formatVersion, params int[] counts)
    {
        var doc = JsonNode.Parse(Read("tests/fixtures/workflow-viewer/minimal.json"))!;
        doc["formatVersion"] = JsonNode.Parse(formatVersion);
        doc["types"] = new JsonArray([.. counts.Select((count, t) => (JsonNode)new JsonObject
        {
            ["name"] = $"type{t}",
            ["initial"] = "s0",
            ["fileScope"] = false,
            ["states"] = new JsonArray([.. Enumerable.Range(0, count).Select(i => (JsonNode)new JsonObject
            {
                ["name"] = $"s{i}",
                ["terminal"] = false,
                ["moves"] = new JsonArray(),
            })]),
        })]);
        return doc.ToJsonString();
    }

    private static JsonElement Parse(string export) => new JsHost().Parse(export);

    // F18
    [Fact]
    public void Export_doc_states_version_2_names_the_five_new_keys_and_holds_the_old_version_message()
    {
        var export = Read("docs/workflow-export.md");

        export.ShouldContain("currently `2`");
        foreach (var key in new[] { "sourceFile", "source", "glossary", "topTypes", "creators" })
        {
            export.Split('\n').Where(l => l.StartsWith($"| `{key}` |", StringComparison.Ordinal) || l.StartsWith($"| `{key}[]` |", StringComparison.Ordinal)).ShouldHaveSingleItem(key);
        }

        export.ShouldContain("export format version 1 is not supported (this viewer reads 2). Export the workflow again with aw export-workflow.");
        Guide.ShouldContain("export format version 1 is not supported (this viewer reads 2). Export the workflow again with aw export-workflow.");
    }

    // Doc1
    [Fact]
    public void Guide_states_version_2_the_v1_message_every_control_every_glossary_term_and_the_esc_order_with_its_no_op()
    {
        var guide = Guide;
        var page = Read("viewer/index.html") + Read("viewer/viewer-map.js") + Read("viewer/viewer.js");

        guide.ShouldContain("export format version 2");
        guide.ShouldContain("export format version 1 is not supported (this viewer reads 2). Export the workflow again with aw export-workflow.");

        // Every control carries its page label in the guide, and that label is on the page.
        string[] controls =
        [
            "Open file", "Load", "Copy link", "All types", "Expand all", "Collapse all", "Zoom in", "Zoom out", "Fit", "Focus", "Image",
            "Show all roles", "Back", "Download", "Creates", "Runs", "Checks", "Diagram", "Details", "Configuration",
        ];
        foreach (var label in controls)
        {
            guide.ShouldContain($"`{label}`", customMessage: label);
            (page.Contains($">{label}<", StringComparison.Ordinal) || page.Contains($"aria-label=\"{label}\"", StringComparison.Ordinal) || page.Contains($"'{label}'", StringComparison.Ordinal))
                .ShouldBeTrue($"page label '{label}'");
        }

        // One glossary row for each term the exporter writes.
        var rows = guide.Split('\n').Where(l => l.StartsWith("| `", StringComparison.Ordinal)).ToList();
        foreach (var term in AgentWorkflow.Application.Flows.WorkflowGlossary.Terms)
        {
            rows.Count(l => l.StartsWith($"| `{term.Term}` | {term.Text} |", StringComparison.Ordinal)).ShouldBe(1, term.Term);
        }

        // The control tables: key order, and the Esc no-op.
        var controlsSection = Section(guide, "Controls");
        controlsSection.ShouldContain("| `Esc` | Undoes one layer per press, in this order: (1) `Focus`");
        controlsSection.ShouldContain("(2) dimming and the picked part");
        controlsSection.ShouldContain("(3) the picked move");
        controlsSection.ShouldContain("`Esc` with a selected state and nothing left to undo (no focus, no dimming, no part, no picked move) does nothing.");
        controlsSection.ShouldContain("Right arrow");
        controlsSection.ShouldContain("Left arrow");
        controlsSection.ShouldContain("ignored");
    }

    // TC67
    [Fact]
    public void Framing_section_says_embedding_is_accepted_and_why_the_page_cannot_forbid_it()
    {
        var section = Section(Guide, "Framing");

        section.ShouldContain("Other sites can embed the viewer page in a frame. This is accepted.");
        section.ShouldContain("GitHub Pages, which hosts the page, cannot send a header that forbids framing");
        section.ShouldContain("the frame-ancestors directive is ignored in a content security policy set by a meta tag");
        section.ShouldContain("The page holds no secrets and no action that changes anything");
    }

    // TC68
    [Fact]
    public void Format_version_row_matches_the_message_the_viewer_gives_for_a_text_version()
    {
        var row = Row(FormatVersionMessage);

        row.ShouldContain("missing or is not a number");
        row.ShouldContain("`\"2\"`");
        var result = Parse(ExportWithStates("\"2\"", 1));
        result.GetProperty("ok").GetBoolean().ShouldBeFalse();
        result.GetProperty("error").GetProperty("problem").GetString().ShouldBe(FormatVersionMessage);
    }

    // TC69
    [Fact]
    public void Size_row_names_the_byte_limit_the_declared_size_rule_and_the_stop_rule_in_no_other_unit()
    {
        var row = Row("larger than 5 MB.");

        row.ShouldContain("5,242,880 bytes");
        row.ShouldContain("When the server declares a size over the limit, the body is not read.");
        row.ShouldContain("Otherwise reading stops once the limit is passed.");
        row.ShouldNotContain("It is not read.");
        Guide.Split('\n').Where(l => l.Contains("5 MB", StringComparison.Ordinal) || l.Contains("5,242,880", StringComparison.Ordinal))
            .ShouldAllBe(l => !l.Contains("character", StringComparison.OrdinalIgnoreCase));
    }

    // TC70
    [Fact]
    public void State_cap_row_matches_the_message_the_viewer_gives_for_1001_states()
    {
        var row = Row(CapRowKey);

        row.ShouldContain("more than 1,000 states, counted across all types");
        row.ShouldContain("Nothing is drawn.");
        var result = Parse(ExportWithStates("2", 600, 401));
        result.GetProperty("ok").GetBoolean().ShouldBeFalse();
        result.GetProperty("error").GetProperty("problem").GetString().ShouldBe(CapRowKey.Replace("<n>", "1001", StringComparison.Ordinal));
    }

    // TC71
    [Fact]
    public void Share_a_view_says_an_unknown_type_is_named_and_its_state_is_not_applied()
    {
        var section = Section(Guide, "Share a view");

        section.ShouldContain("An unknown `type` shows the first type with its initial state, and the notice names the type; a `state` given with it is not applied, and the notice says so.");
        section.ShouldNotContain("shows the first type or the type's initial state and says which name it did not find");
    }

    // C1
    [Fact]
    public void Guide_describes_end_states_with_a_dashed_border_and_the_start_and_end_tags()
    {
        var guide = Guide;
        var line = guide.Split('\n').Single(l => l.StartsWith("- **States.**", StringComparison.Ordinal));

        line.ShouldContain("dashed border");
        line.ShouldContain("`end`");
        line.ShouldContain("`start`");
        guide.ShouldNotContain("double border", Case.Insensitive);
    }

    // C2
    [Fact]
    public void The_viewer_source_draws_end_states_dashed_and_tags_them_end()
    {
        Regex.IsMatch(Read("viewer/viewer.css"), @"\.sheet \.node\.end \.box\s*\{[^}]*stroke-dasharray").ShouldBeTrue();
        Read("viewer/viewer-map.js").ShouldContain("'end'");
    }
}
