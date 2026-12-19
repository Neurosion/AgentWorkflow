using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Docs;

// docs/workflow-viewer.md: how to open, load and share a workflow, the fixed error messages, and the warning about shared links.
public sealed class WorkflowViewerDocsTests
{
    private const string SharedText = "A picked file has no web address to share. Host the file and load it by address to share the view.";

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
        })
        {
            viewer.ShouldContain(text);
        }
    }
}
