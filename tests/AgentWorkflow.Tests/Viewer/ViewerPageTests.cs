using System.Security.Cryptography;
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

    private const string VendorPrefix = "viewer/vendor/";
    private const string ElkSha256 = "f17e0d78eb2b7262907c4503376399f75a4c6e78cfbc6ad677c94a3def5cd54c";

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

    // Vendored third-party files are scanned for sinks but not for addresses, styles or worker use: they hold namespace URIs and library code, never fetched or edited.
    private static IReadOnlyList<(string Name, string Text)> OwnFiles() =>
        [.. Files().Where(f => !f.Name.StartsWith(VendorPrefix, StringComparison.Ordinal))];

    private static IReadOnlyList<(string Name, string Text)> OwnScripts() =>
        [.. OwnFiles().Where(f => f.Name.EndsWith(".js", StringComparison.Ordinal))];

    private static IEnumerable<string> PageRefs() =>
        Regex.Matches(Viewer("index.html"), @"<(?:script[^>]*\ssrc|link[^>]*\shref)=""([^""]*)""").Select(m => "viewer/" + m.Groups[1].Value);

    private static IEnumerable<string> Missing(IEnumerable<string> scanned, IEnumerable<string> expected) =>
        expected.Where(e => !scanned.Contains(e, StringComparer.Ordinal));

    private static string ViewerPath(string file) => Path.GetRelativePath(SourceTree.Root, file).Replace('\\', '/');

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
        files.ShouldNotBeEmpty();
        files.Where(f => dataUse.IsMatch(f.Text)).ShouldBeEmpty();
    }

    // TC34
    [Fact]
    public void Script_sets_no_inline_style()
    {
        string[] hostile = ["e.setAttribute('style','x')", "e.setAttributeNS(null, \"style\", v)", "el('div', { style: 'x' })", "e.style.cssText = v", "html = '<style>'"];

        hostile.Where(h => !StyleSink.IsMatch(h)).ShouldBeEmpty();
        OwnScripts().Select(f => f.Name).ShouldContain("viewer/viewer.js");
        OwnScripts().Where(f => StyleSink.IsMatch(f.Text)).Select(f => f.Name).ShouldBeEmpty();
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

        var scripts = Regex.Matches(html, @"<script\s+src=""([^""]*)""").Select(m => m.Groups[1].Value).ToList();

        scripts.Distinct().Count().ShouldBe(scripts.Count);
        scripts.ShouldBe(["vendor/elk.bundled.js", "export-model.js", "viewer-graph.js", "viewer-detail.js", "viewer-nav.js", "viewer-load.js", "viewer-map.js", "viewer.js"]);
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
        var external = OwnFiles().SelectMany(f => urls.Matches(f.Text.Replace(Csp, string.Empty)).Select(m => (f.Name, Url: m.Value)))
            .Where(u => u.Url != Placeholder).ToList();
        var css = OwnFiles().Where(f => f.Name.EndsWith(".css", StringComparison.Ordinal)).Select(f => f.Text).ToList();

        external.ShouldBeEmpty();
        OwnFiles().Any(f => f.Text.Contains("//cdn", StringComparison.Ordinal)).ShouldBeFalse();
        css.ShouldNotBeEmpty();
        css.ShouldAllBe(c => !c.Contains("@import") && !Regex.IsMatch(c, @"url\((?!data:)"));
        urls.Matches("<script src=\"https://cdn.example/x.js\">").Count.ShouldBe(1);
    }

    // TC39, E3
    [Fact]
    public void Scan_covers_every_script_sheet_and_vendor_file_the_page_uses()
    {
        var scanned = Files().Select(f => f.Name).ToList();
        var onDisk = Directory.EnumerateFiles(ViewerDir, "*", SearchOption.AllDirectories).Select(ViewerPath).ToList();

        Missing(["viewer/a.js"], ["viewer/a.js", "viewer/b.js"]).ShouldBe(["viewer/b.js"]);
        PageRefs().ShouldNotBeEmpty();
        Missing(scanned, PageRefs()).ShouldBeEmpty();
        onDisk.ShouldContain("viewer/vendor/elk.bundled.js");
        Missing(scanned, onDisk).ShouldBeEmpty();
    }

    // E1
    [Fact]
    public void Vendored_layout_engine_matches_its_pinned_checksum()
    {
        var bytes = File.ReadAllBytes(Path.Combine(ViewerDir, "vendor", "elk.bundled.js"));

        Convert.ToHexStringLower(SHA256.HashData(bytes)).ShouldBe(ElkSha256);
        Convert.ToHexStringLower(SHA256.HashData([.. bytes, (byte)' '])).ShouldNotBe(ElkSha256);
        Viewer(Path.Combine("vendor", "README.md")).ShouldContain($"`{ElkSha256}`");
    }

    // E2
    [Fact]
    public void Vendored_layout_engine_carries_its_licence_and_notice()
    {
        var readme = Viewer(Path.Combine("vendor", "README.md"));
        var notices = File.ReadAllText(Path.Combine(SourceTree.Root, "THIRD-PARTY-NOTICES.md"));
        var entry = notices[notices.IndexOf("## elkjs", StringComparison.Ordinal)..];

        Viewer(Path.Combine("vendor", "LICENSE-elkjs")).ShouldContain("Eclipse Public License - v 2.0");
        readme.ShouldContain("0.12.2");
        readme.ShouldContain("https://registry.npmjs.org/elkjs/-/elkjs-0.12.2.tgz");
        readme.ShouldContain("EPL-2.0");
        entry.ShouldContain("0.12.2");
        entry.ShouldContain("Eclipse Public License 2.0");
        entry.ShouldContain("viewer/vendor/LICENSE-elkjs");
    }

    // E4
    [Fact]
    public void Only_the_vendor_folder_is_left_out_of_the_address_scan()
    {
        var urls = new Regex(@"https?://[^\s'""`)]*");
        var vendor = Files().Where(f => f.Name.StartsWith(VendorPrefix, StringComparison.Ordinal)).ToList();

        OwnFiles().Select(f => f.Name).Concat(vendor.Select(f => f.Name)).Order(StringComparer.Ordinal).ShouldBe(Files().Select(f => f.Name));
        vendor.Any(f => urls.IsMatch(f.Text)).ShouldBeTrue();
        OwnFiles().Where(f => urls.Matches(f.Text.Replace(Csp, string.Empty)).Any(m => m.Value != Placeholder)).ShouldBeEmpty();
    }

    // E7
    [Fact]
    public void Csp_text_is_pinned()
    {
        Csp.ShouldBe("default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self' https: http:; base-uri 'none'; form-action 'none'");
        Viewer("index.html").ShouldContain($"content=\"{Csp}\"");
    }

    // E8
    [Fact]
    public void Own_scripts_start_no_worker_and_paint_no_image_source()
    {
        string[] banned = ["workerUrl", "new Worker", "new Image", "toDataURL"];

        OwnScripts().SelectMany(f => banned.Where(b => f.Text.Contains(b, StringComparison.Ordinal)).Select(b => $"{f.Name}: {b}")).ShouldBeEmpty();
        Csp.ShouldNotContain("blob:");
    }

    // S1
    [Fact]
    public void Page_holds_every_control_with_an_accessible_name_and_back_starts_disabled()
    {
        var html = Viewer("index.html");
        string[] ids = ["open", "file", "address", "copy", "load", "tabs", "family", "expand", "collapse", "zoom-in", "zoom-out", "fit", "focus", "image",
            "legend", "back", "source-download", "fold-diagram", "fold-details", "fold-source", "rail-diagram", "rail-details", "rail-source"];

        ids.Where(id => !Regex.IsMatch(html, $"id=\"{id}\"")).ShouldBeEmpty();
        string[] buttons = ["open", "copy", "load", "expand", "collapse", "zoom-in", "zoom-out", "fit", "focus", "image", "back", "source-download", "fold-diagram", "fold-details", "fold-source"];
        foreach (var id in buttons)
        {
            var tag = Regex.Match(html, $"<button[^>]*id=\"{id}\"[^>]*>(.*?)</button>", RegexOptions.Singleline);
            tag.Success.ShouldBeTrue(id);
            (tag.Value.Contains("aria-label=\"") || tag.Groups[1].Value.Trim().Length > 0).ShouldBeTrue(id);
        }
        Regex.IsMatch(html, "<button[^>]*id=\"back\"[^>]*\\sdisabled").ShouldBeTrue();
        Regex.IsMatch(html, "<input[^>]*id=\"address\"[^>]*aria-label=").ShouldBeTrue();
        Viewer("viewer-map.js").ShouldContain("'show-all-roles'");
        Viewer("viewer-map.js").ShouldContain("'Show all roles'");
        Viewer("viewer-map.js").ShouldContain("type = 'checkbox'");
    }

    // S7
    [Fact]
    public void Panes_carry_the_labels_Diagram_Details_and_Configuration()
    {
        var html = Viewer("index.html");

        foreach (var label in new[] { "Diagram", "Details", "Configuration" })
        {
            Regex.IsMatch(html, $"aria-label=\"{label}\"").ShouldBeTrue(label);
            Regex.IsMatch(html, $"class=\"rail\"[^>]*>{label}</button>").ShouldBeTrue(label);
        }
    }

    // S8
    [Fact]
    public void Shell_holds_the_fixed_texts_for_any_state_moves_and_the_part_message()
    {
        var shell = Viewer("viewer.js");

        shell.ShouldContain("From any open state");
        shell.ShouldContain("Bright states use \u201C");
        shell.ShouldContain("\u201D. Esc clears.");
    }
}
