using System.Net;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Samples.WorkflowPages;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// scripts/build-workflow-pages.ps1 site output: workflows/index.html, the viewer copy and the root redirect.
[Collection(WorkflowPagesScriptCollection.Name)]
public sealed class WorkflowPagesSiteTests : IDisposable
{
    private static readonly string ViewerSource = Path.Combine(PagesHarness.RepoRoot, "viewer");

    private readonly PagesHarness _h = new();

    public void Dispose() => _h.Dispose();

    private PagesHarness.Result RunOk(string? viewer = null)
    {
        var result = _h.Run(viewer: viewer);
        result.Exit.ShouldBe(0, result.Both);
        return result;
    }

    private string IndexHtml => File.ReadAllText(Path.Combine(_h.Site, "workflows", "index.html"));

    private static string[] Hrefs(string html) =>
        [.. Regex.Matches(html, "<li><a href=\"([^\"]*)\">").Select(m => WebUtility.HtmlDecode(m.Groups[1].Value))];

    [Fact]
    public void S1_Index_has_one_entry_per_fixture_and_each_href_resolves_to_the_viewer_and_the_export()
    {
        RunOk();

        var html = IndexHtml;
        var hrefs = Hrefs(html);
        hrefs.ShouldBe([
            "../viewer/index.html?url=../workflows/alpha.json",
            "../viewer/index.html?url=../workflows/beta.json",
            "../viewer/index.html?url=../workflows/features/01-gamma.json"]);
        Regex.Matches(html, "<code>([^<]*)</code>").Select(m => m.Groups[1].Value).ToArray()
            .ShouldBe(["samples/alpha.workflow.yaml", "samples/beta.workflow.yaml", "samples/features/01-gamma.workflow.yaml"]);
        foreach (var href in hrefs)
        {
            var viewerPage = Path.GetFullPath(Path.Combine(_h.Site, "workflows", href.Split('?')[0]));
            File.Exists(viewerPage).ShouldBeTrue(href);
            var url = Regex.Match(href, @"\?url=(.*)$").Groups[1].Value;
            File.Exists(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(viewerPage)!, url))).ShouldBeTrue(href);
        }
    }

    [Fact]
    public void S2_Viewer_copy_is_the_source_files_byte_for_byte_with_nothing_extra()
    {
        RunOk();

        var copy = PagesHarness.Hashes(Path.Combine(_h.Site, "viewer"));
        copy.ShouldNotBeEmpty();
        copy.ShouldBe(PagesHarness.Hashes(ViewerSource));
    }

    [Fact]
    public void S3_Copied_viewer_page_keeps_its_content_security_policy()
    {
        RunOk();

        static string Policy(string folder)
        {
            var html = File.ReadAllText(Path.Combine(folder, "index.html"));
            return Regex.Match(html, "<meta http-equiv=\"Content-Security-Policy\" content=\"([^\"]*)\"").Groups[1].Value;
        }

        var source = Policy(ViewerSource);
        source.ShouldNotBeEmpty();
        Policy(Path.Combine(_h.Site, "viewer")).ShouldBe(source);
    }

    [Fact]
    public void S4_Viewer_param_selects_the_copied_folder_and_a_changed_source_is_recopied()
    {
        var custom = Path.Combine(_h.Root, "custom-viewer");
        Directory.CreateDirectory(custom);
        File.WriteAllText(Path.Combine(custom, "index.html"), "<!doctype html><title>custom</title>\n");
        File.WriteAllText(Path.Combine(custom, "viewer.js"), "// one\n");

        RunOk(custom);
        File.ReadAllText(Path.Combine(_h.Site, "viewer", "viewer.js")).ShouldBe("// one\n");
        File.WriteAllText(Path.Combine(custom, "viewer.js"), "// two\n");
        File.WriteAllText(Path.Combine(custom, "index.html"), "<!doctype html><title>custom two</title>\n");
        File.WriteAllText(Path.Combine(custom, "extra.css"), "a{}\n");
        RunOk(custom);

        PagesHarness.Hashes(Path.Combine(_h.Site, "viewer")).ShouldBe(PagesHarness.Hashes(custom));
    }

    [Fact]
    public void S5_Added_renamed_and_removed_fixtures_change_the_index_and_exports_to_match()
    {
        RunOk();
        File.WriteAllText(_h.SamplePath("features/02-delta.workflow.yaml"), File.ReadAllText(_h.SamplePath("features/01-gamma.workflow.yaml")).Replace("Gamma", "Delta"));
        File.Delete(_h.SamplePath("beta.workflow.yaml"));

        RunOk();

        Hrefs(IndexHtml).ShouldBe([
            "../viewer/index.html?url=../workflows/alpha.json",
            "../viewer/index.html?url=../workflows/features/01-gamma.json",
            "../viewer/index.html?url=../workflows/features/02-delta.json"]);
        PagesHarness.Hashes(Path.Combine(_h.Site, "workflows")).Keys
            .ShouldBe(["alpha.json", "features/01-gamma.json", "features/02-delta.json", "index.html"]);
    }

    [Fact]
    public void S6_Entry_names_are_html_encoded()
    {
        var alpha = _h.SamplePath("alpha.workflow.yaml");
        var text = File.ReadAllText(alpha);
        var renamed = Regex.Replace(text, @"(?m)^id: Alpha$", "id: \"A&B <x>\"");
        renamed.ShouldNotBe(text, "fixture alpha has no id line to rename");
        File.WriteAllText(alpha, renamed);

        RunOk();

        IndexHtml.ShouldContain(">A&amp;B &lt;x&gt;</a>");
        IndexHtml.ShouldNotContain("<x>");
    }

    [Fact]
    public void S7_Root_index_redirects_to_the_workflows_section()
    {
        RunOk();

        var root = File.ReadAllText(Path.Combine(_h.Site, "index.html"));
        root.ShouldContain("content=\"0; url=workflows/\"");
        File.Exists(Path.Combine(_h.Site, "workflows", "index.html")).ShouldBeTrue();
    }

    [Fact]
    public void S8_Two_runs_give_a_byte_identical_site()
    {
        RunOk();
        var first = PagesHarness.Hashes(_h.Site);
        RunOk();

        PagesHarness.Hashes(_h.Site).ShouldBe(first);
        first.Keys.ShouldContain("index.html");
        first.Keys.ShouldContain("workflows/index.html");
        first.Keys.ShouldContain("viewer/index.html");
    }

    [Fact]
    public void S9_Missing_viewer_fails_naming_the_folder_and_leaves_every_output_unchanged()
    {
        RunOk();
        var before = PagesHarness.Hashes(_h.Site);
        var pagesBefore = PagesHarness.Hashes(_h.Pages);
        File.Delete(_h.SamplePath("beta.workflow.yaml"));
        var empty = Path.Combine(_h.Root, "no-viewer");
        Directory.CreateDirectory(empty);

        var result = _h.Run(viewer: empty);

        result.Exit.ShouldBe(1);
        PagesHarness.ErrorLine(result, empty);
        PagesHarness.Hashes(_h.Site).ShouldBe(before);
        PagesHarness.Hashes(_h.Pages).ShouldBe(pagesBefore);
        Directory.Exists(PagesHarness.Staging).ShouldBeFalse();
    }
}
