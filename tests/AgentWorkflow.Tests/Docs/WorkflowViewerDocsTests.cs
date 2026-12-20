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

    private const string FormatVersionMessage = "not a workflow export: formatVersion must be the number 1.";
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
            "export format version 2 is not supported (this viewer reads 1).",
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
        row.ShouldContain("`\"1\"`");
        var result = Parse(ExportWithStates("\"1\"", 1));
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
        var result = Parse(ExportWithStates("1", 600, 401));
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
}
