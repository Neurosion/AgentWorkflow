using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// Static checks of viewer/: the page has no DOM test runner, so what the export text may reach is pinned by scanning the files.
// Scans only the viewer folder; other .html files in the repo are not its concern.
public sealed class ViewerPageTests
{
    private const string Csp = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self' https: http:; base-uri 'none'; form-action 'none'";
    private const string ShareText = "A picked file has no web address to share. Host the file and load it by address to share the view.";
    private const string Placeholder = "https://example.org/kanban.json";

    private static readonly string ViewerDir = Path.Combine(SourceTree.Root, "viewer");

    private static readonly string[] Sinks = ["innerHTML", "outerHTML", "insertAdjacentHTML", "document.write", "srcdoc", "javascript:"];

    private static readonly Regex[] CodeSinks =
    [
        new(@"\beval\s*\(", RegexOptions.None),
        new(@"\bFunction\s*\(", RegexOptions.None),
        new(@"\bset(Timeout|Interval)\s*\(\s*['""`]", RegexOptions.None),
    ];

    private static readonly Regex StyleSink = new(@"setAttribute(NS)?\s*\([^)]*['""`]style['""`]|\.style\.cssText|['""]?style['""]?\s*:|<style", RegexOptions.None);

    private static IReadOnlyList<(string Name, string Text)> Files() =>
        [.. Directory.EnumerateFiles(ViewerDir, "*", SearchOption.AllDirectories)
            .Select(f => (Name: Path.GetRelativePath(SourceTree.Root, f).Replace('\\', '/'), Text: File.ReadAllText(f)))
            .OrderBy(f => f.Name, StringComparer.Ordinal)];

    private static string Viewer(string name) => File.ReadAllText(Path.Combine(ViewerDir, name));

    private static bool HasSink(string text) => Sinks.Any(s => text.Contains(s, StringComparison.Ordinal)) || CodeSinks.Any(r => r.IsMatch(text));

    private static int Count(string text, string needle) => Regex.Count(text, Regex.Escape(needle));

    // TC32
    [Fact]
    public void No_file_holds_an_html_or_code_sink()
    {
        string[] hostile = ["x.innerHTML = s", "el.outerHTML = s", "e.insertAdjacentHTML('a', s)", "document.write(s)", "f.srcdoc = s", "href = 'javascript:x'",
            "eval (s)", "new Function('a')", "setTimeout(\"f()\", 1)", "setInterval( `x`, 1)"];
        string[] clean = ["retrieval(x)", "myFunction(x)", "setTimeout(function () {}, 1)", "setTimeout(() => f(), 1)"];

        hostile.Where(h => !HasSink(h)).ShouldBeEmpty();
        clean.Where(HasSink).ShouldBeEmpty();
        Files().Where(f => HasSink(f.Text)).Select(f => f.Name).ShouldBeEmpty();
    }

    // TC33
    [Fact]
    public void Page_declares_the_csp_and_holds_no_inline_code()
    {
        var html = Viewer("index.html");

        Regex.Matches(html, @"<meta\s+http-equiv=""Content-Security-Policy""\s+content=""([^""]*)""").Select(m => m.Groups[1].Value).ShouldBe([Csp]);
        Regex.Matches(html, @"<script\b[^>]*>(.*?)</script>", RegexOptions.Singleline).Select(m => m.Groups[1].Value.Trim()).ShouldAllBe(body => body.Length == 0);
        html.ShouldNotContain("<style");
        Regex.IsMatch(html, @"\sstyle\s*=").ShouldBeFalse();
        Regex.IsMatch(html, @"\son[a-z]+\s*=").ShouldBeFalse();
        var refs = Regex.Matches(html, @"<(?:script[^>]*\ssrc|link[^>]*\shref)=""([^""]*)""").Select(m => m.Groups[1].Value).ToList();
        refs.ShouldNotBeEmpty();
        refs.ShouldAllBe(r => !r.Contains(':') && !r.StartsWith('/') && File.Exists(Path.Combine(ViewerDir, r)));
        Regex.IsMatch("<p style=\"x\">", @"\sstyle\s*=").ShouldBeTrue();
        Regex.IsMatch("<b onclick=\"f()\">", @"\son[a-z]+\s*=").ShouldBeTrue();
    }

    // TC65
    [Fact]
    public void Csp_text_holds_no_data_address()
    {
        Csp.ShouldNotContain("data:");
        Viewer("index.html").ShouldNotContain("data:", Case.Insensitive);
    }

    // TC66
    [Fact]
    public void Page_and_style_sheets_name_no_data_address()
    {
        var dataUse = new Regex(@"(url\(|\bsrc\s*=|\bhref\s*=)\s*[""']?\s*data:", RegexOptions.IgnoreCase);
        var files = Files().Where(f => f.Name.EndsWith(".html", StringComparison.Ordinal) || f.Name.EndsWith(".css", StringComparison.Ordinal)).ToList();

        dataUse.IsMatch("a { background: url(\"data:image/png;base64,x\") }").ShouldBeTrue();
        dataUse.IsMatch("<img src='DATA:x'>").ShouldBeTrue();
        files.Select(f => f.Name).ShouldBe(["viewer/index.html", "viewer/viewer.css"]);
        files.Where(f => dataUse.IsMatch(f.Text)).ShouldBeEmpty();
    }

    // TC34
    [Fact]
    public void Script_sets_no_inline_style()
    {
        string[] hostile = ["e.setAttribute('style','x')", "e.setAttributeNS(null, \"style\", v)", "el('div', { style: 'x' })", "e.style.cssText = v", "html = '<style>'"];

        hostile.Where(h => !StyleSink.IsMatch(h)).ShouldBeEmpty();
        StyleSink.IsMatch(Viewer("viewer.js")).ShouldBeFalse();
    }

    // TC35
    [Fact]
    public void Share_text_appears_once_and_the_address_is_replaced_not_pushed()
    {
        var all = string.Concat(Files().Select(f => f.Text));

        Count(all, ShareText).ShouldBe(1);
        all.ShouldContain("history.replaceState");
        all.ShouldNotContain("history.pushState");
    }

    // TC36
    [Fact]
    public void Page_loads_the_scripts_in_order_and_shell_uses_the_query_helpers()
    {
        var html = Viewer("index.html");

        Regex.Matches(html, @"<script\s+src=""([^""]*)""").Select(m => m.Groups[1].Value).ShouldBe(["export-model.js", "viewer-load.js", "viewer.js"]);
        html.ShouldNotContain("type=\"module\"");
        Viewer("viewer.js").ShouldContain("AwLoad.readQuery");
        Viewer("viewer.js").ShouldContain("AwLoad.writeQuery");
        Files().Where(f => f.Text.Contains("URLSearchParams", StringComparison.Ordinal)).ShouldBeEmpty();
    }

    // TC37
    [Fact]
    public void Error_frame_is_written_once()
    {
        Count(Viewer("viewer.js"), "Could not load ").ShouldBe(1);
    }

    // TC38
    [Fact]
    public void No_file_names_an_external_address()
    {
        var urls = new Regex(@"https?://[^\s'""`)]*");
        var external = Files().SelectMany(f => urls.Matches(f.Text.Replace(Csp, string.Empty)).Select(m => (f.Name, Url: m.Value)))
            .Where(u => u.Url != Placeholder).ToList();
        var css = Files().Where(f => f.Name.EndsWith(".css", StringComparison.Ordinal)).Select(f => f.Text).ToList();

        external.ShouldBeEmpty();
        Files().Any(f => f.Text.Contains("//cdn", StringComparison.Ordinal)).ShouldBeFalse();
        css.ShouldNotBeEmpty();
        css.ShouldAllBe(c => !c.Contains("@import") && !Regex.IsMatch(c, @"url\((?!data:)"));
        urls.Matches("<script src=\"https://cdn.example/x.js\">").Count.ShouldBe(1);
    }

    // TC39
    [Fact]
    public void Scan_covers_every_viewer_file()
    {
        Files().Select(f => f.Name).ShouldBe(["viewer/export-model.js", "viewer/index.html", "viewer/viewer-load.js", "viewer/viewer.css", "viewer/viewer.js"]);
    }
}
