using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// The DOM shell (viewer.js) run on the DOM stub: which load controls a view shows, with and without a `url` in the page address.
public sealed class ViewerShellTests
{
    private const string Linked = "?url=ok.json";

    private static readonly string Ok = File.ReadAllText(Path.Combine(SourceTree.Root, "tests", "fixtures", "workflow-viewer", "labels-three-moves.json"));
    private static readonly string Other = Ok.Replace("\"id\":\"Labels\"", "\"id\":\"B\"", StringComparison.Ordinal);

    private static string Page(string name) => File.ReadAllText(Path.Combine(SourceTree.Root, "viewer", name)).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static ViewerPage Boot(string search = "") => ViewerPage.Boot(search, p => p.Route("ok.json", Ok));

    private static string Query(string address) => "?url=" + Uri.EscapeDataString(address);

    private static void ControlsShown(ViewerPage page, bool shown) => page.Hidden("load-controls").ShouldBe(!shown, "#load-controls hidden");

    // The message the Load button gives for the same address on a page with no `url`.
    private static string NormalMessage(string address, Action<ViewerPage> arrange)
    {
        var page = ViewerPage.Boot("", arrange);
        page.LoadAddress(address);
        page.Hidden("error").ShouldBeFalse();
        return page.Text("error");
    }

    private static void LinkedLoadFailed(ViewerPage page, string expected)
    {
        page.Hidden("error").ShouldBeFalse("#error hidden");
        page.Text("error").ShouldBe(expected);
        ControlsShown(page, true);
        page.Hidden("view").ShouldBeTrue("#view hidden");
    }

    // C1
    [Fact]
    public void Markup_hides_the_load_controls_and_the_prompt_and_keeps_copy_link_outside()
    {
        var html = Page("index.html");
        var header = Regex.Match(html, "<header class=\"topbar\">(?<body>.*?)</header>", RegexOptions.Singleline).Groups["body"].Value;
        var span = Regex.Match(header, "<span id=\"load-controls\" class=\"load-controls\" hidden>(?<body>.*?)</span>", RegexOptions.Singleline);
        span.Success.ShouldBeTrue("load-controls span");

        Regex.Matches(span.Groups["body"].Value, " id=\"([^\"]*)\"").Select(m => m.Groups[1].Value).ShouldBe(["open", "file", "address", "load"]);
        Regex.Matches(header.Remove(span.Index, span.Length), " id=\"([^\"]*)\"").Select(m => m.Groups[1].Value).ShouldBe(["key", "copy"]);
        Regex.IsMatch(html, "<[^>]* id=\"empty\"[^>]* hidden>").ShouldBeTrue("#empty hidden");
    }

    // C2
    [Fact]
    public void Css_leaves_no_gap_for_hidden_controls_and_does_not_grow_the_panes()
    {
        var css = Page("viewer.css");

        Regex.Matches(css, @"\.load-controls\b[^{]*\{(?<body>[^}]*)\}").Select(m => m.Groups["body"].Value.Trim()).ShouldBe(["display: contents;"]);
        css.ShouldContain("[hidden] { display: none !important; }");
        Regex.Matches(css, @"\.panes\b[^{]*\{(?<body>[^}]*)\}").Select(m => m.Groups["body"].Value.Trim()).ShouldBe(
        [
            "display: flex; gap: 0; margin: 8px 16px 12px; height: calc(100vh - 230px); min-height: 520px;",
            "flex-direction: column; height: auto; gap: 6px;",
        ]);
    }

    // C3
    [Fact]
    public void Linked_view_shows_no_load_controls_while_loading_or_loaded()
    {
        var page = ViewerPage.Boot(Linked, p =>
        {
            p.Route("ok.json", Ok);
            p.Run("__net.hold = true;");
        });

        ControlsShown(page, false);
        page.Hidden("empty").ShouldBeTrue();
        page.Hidden("view").ShouldBeTrue();
        page.Fetches.ShouldBe(1);

        page.Release();

        page.WorkflowShown("Labels");
        ControlsShown(page, false);
        page.Hidden("empty").ShouldBeTrue();
    }

    // C4
    [Fact]
    public void Without_url_a_picked_file_loads()
    {
        var page = Boot();
        ControlsShown(page, true);
        page.Hidden("empty").ShouldBeFalse();
        page.Hidden("view").ShouldBeTrue();

        page.Pick("ok.json", Ok);

        page.Reads("ok.json").ShouldBe(1);
        page.WorkflowShown("Labels");
        page.Hidden("empty").ShouldBeTrue();
        ControlsShown(page, true);
    }

    // C5
    [Fact]
    public void Without_url_a_dropped_file_loads()
    {
        var page = Boot();

        page.Drag("dragover").ShouldBeTrue();
        page.DropTarget.ShouldBeTrue();
        page.Drag("drop", "ok.json", Ok).ShouldBeTrue();

        page.DropTarget.ShouldBeFalse();
        page.WorkflowShown("Labels");
        ControlsShown(page, true);
    }

    // C6
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Without_url_an_entered_address_loads(bool enter)
    {
        var page = Boot();

        if (enter) page.PressEnter("ok.json");
        else page.LoadAddress("ok.json");

        page.Fetches.ShouldBe(1);
        page.WorkflowShown("Labels");
        ControlsShown(page, true);
        page.Search.ShouldContain("url=ok.json");
    }

    // C7
    [Theory]
    [InlineData("gone.json", null, 1)]
    [InlineData("missing.json", "{ status: 404 }", 1)]
    [InlineData("big.json", "{ length: 5 * 1024 * 1024 + 1 }", 1)]
    [InlineData("javascript:alert(1)", null, 0)]
    public void Failed_linked_fetch_shows_the_usual_message_and_brings_the_controls_back(string address, string? route, int fetches)
    {
        void Arrange(ViewerPage p)
        {
            if (route is not null) p.Run($"__net.routes[{JsHost.Literal(address)}] = {route};");
        }

        var page = ViewerPage.Boot(Query(address), Arrange);

        LinkedLoadFailed(page, NormalMessage(address, Arrange));
        page.Fetches.ShouldBe(fetches);
        page.Hidden("empty").ShouldBeTrue();
        page.Value("address").ShouldBe(address);
    }

    // C8
    [Fact]
    public void Linked_file_that_is_no_export_brings_the_controls_back()
    {
        static void Arrange(ViewerPage p) => p.Route("bad.json", "{\"x\":1}");

        var page = ViewerPage.Boot(Query("bad.json"), Arrange);

        LinkedLoadFailed(page, NormalMessage("bad.json", Arrange));
    }

    // C9
    [Fact]
    public void Linked_map_that_fails_to_draw_brings_the_controls_back()
    {
        static void Arrange(ViewerPage p)
        {
            p.Route("ok.json", Ok);
            p.Run("globalThis.ELK = function () { this.layout = () => Promise.reject(new Error('boom')); };");
        }

        var page = ViewerPage.Boot(Linked, Arrange);

        const string Message = "Could not load ok.json: could not draw the map: boom";
        NormalMessage("ok.json", Arrange).ShouldBe(Message);
        LinkedLoadFailed(page, Message);
    }

    // C10
    [Theory]
    [InlineData("pick")]
    [InlineData("drop")]
    [InlineData("address")]
    public void After_a_failed_link_every_way_of_loading_works(string way)
    {
        var page = Boot("?url=gone.json");

        if (way == "pick") page.Pick("ok.json", Ok);
        else if (way == "drop") page.Drag("drop", "ok.json", Ok);
        else page.LoadAddress("ok.json");

        page.WorkflowShown("Labels");
        ControlsShown(page, true);

        page.Drag("drop", "other.json", Other);

        page.WorkflowShown("B");
        ControlsShown(page, true);
    }

    // C11
    [Fact]
    public void Copied_link_opens_the_same_type_and_state_without_load_controls()
    {
        var page = Boot(Linked);
        const string Tab = "document.getElementById('tabs').find((n) => n.tag === 'button' && n.textContent === 't')";
        page.Eval(Tab + ".classList.contains('selected')").GetBoolean().ShouldBeFalse();
        page.Run(Tab + ".click();");
        page.Run("document.getElementById('guide').find((n) => n.tag === 'button' && n.textContent.startsWith('View')).click();");
        page.Click("copy");
        var copied = page.Eval("__copied[__copied.length - 1]").GetString()!;
        var search = copied[copied.IndexOf('?', StringComparison.Ordinal)..];
        search.ShouldBe("?url=ok.json&type=t&state=B");

        var reopened = Boot(search);

        reopened.WorkflowShown("Labels");
        reopened.Text("title").ShouldBe("B");
        reopened.Eval(Tab + ".classList.contains('selected')").GetBoolean().ShouldBeTrue();
        ControlsShown(reopened, false);
        reopened.Hidden("empty").ShouldBeTrue();
    }

    // C12
    [Fact]
    public void Drop_on_a_linked_view_is_ignored()
    {
        var page = Boot(Linked);
        page.WorkflowShown("Labels");

        page.Drag("dragover").ShouldBeTrue();
        page.DropTarget.ShouldBeFalse();
        page.Drag("dragleave");
        page.DropTarget.ShouldBeFalse();
        page.Drag("drop", "other.json", Other).ShouldBeTrue();

        page.DropTarget.ShouldBeFalse();
        page.Reads("other.json").ShouldBe(0);
        page.WorkflowShown("Labels");
        ControlsShown(page, false);
    }

    // C13
    [Fact]
    public void Drop_while_the_link_loads_is_ignored()
    {
        var page = ViewerPage.Boot(Linked, p =>
        {
            p.Route("ok.json", Ok);
            p.Run("__net.hold = true;");
        });

        page.Drag("drop", "other.json", Other).ShouldBeTrue();

        page.Reads("other.json").ShouldBe(0);
        page.Hidden("view").ShouldBeTrue();
        page.Release();
        page.WorkflowShown("Labels");
    }

    // C14
    [Theory]
    [InlineData("Nope", null)]
    [InlineData("t", "nope")]
    public void Unknown_type_or_state_in_a_link_is_named_without_load_controls(string type, string? state)
    {
        var page = Boot(Linked + "&type=" + type + (state is null ? string.Empty : "&state=" + state));
        var wanted = state is null ? "undefined" : JsHost.Literal(state);
        var notice = page.Eval($"AwExport.choose(AwExport.parse({JsHost.Literal(Ok)}, 'ok.json').workflow, {JsHost.Literal(type)}, {wanted}).notice").GetString();

        notice.ShouldNotBeNullOrEmpty();
        page.Hidden("notice").ShouldBeFalse();
        page.Text("notice").ShouldBe(notice);
        page.WorkflowShown("Labels");
        ControlsShown(page, false);
    }

    // X1
    [Theory]
    [InlineData("?url=")]
    [InlineData("?type=T&state=S")]
    [InlineData("?url=&url=")]
    public void Empty_or_absent_url_keeps_the_load_controls(string search)
    {
        var page = Boot(search);

        ControlsShown(page, true);
        page.Hidden("empty").ShouldBeFalse();
        page.Hidden("view").ShouldBeTrue();
        page.Fetches.ShouldBe(0);
    }

    // X2
    [Fact]
    public void Blank_url_fails_with_the_controls_shown()
    {
        var page = ViewerPage.Boot("?url=%20", p => p.Run("__net.hold = true;"));
        ControlsShown(page, false);

        page.Release();

        page.Hidden("error").ShouldBeFalse();
        ControlsShown(page, true);
    }

    // X3
    [Fact]
    public void Second_failure_replaces_the_message_and_keeps_the_controls()
    {
        var page = ViewerPage.Boot("?url=gone.json");

        page.LoadAddress("also-gone.json");

        LinkedLoadFailed(page, NormalMessage("also-gone.json", _ => { }));
    }

    // X4
    [Fact]
    public void Reload_after_loading_by_address_opens_the_linked_view()
    {
        var page = Boot();
        page.LoadAddress("ok.json");

        var reloaded = Boot(page.Search);

        reloaded.WorkflowShown("Labels");
        ControlsShown(reloaded, false);
    }

    // X5
    [Fact]
    public void Reload_after_picking_a_file_shows_the_load_controls()
    {
        var page = Boot();
        page.Pick("ok.json", Ok);

        var reloaded = Boot(page.Search);

        page.Search.ShouldNotContain("url=");
        ControlsShown(reloaded, true);
    }

    // X6
    [Fact]
    public void Dom_stub_reflects_hidden_and_clears_children()
    {
        var page = ViewerPage.Blank();
        page.Hidden("view").ShouldBeTrue();
        page.Run("globalThis.n = document.createElement('div'); n.setAttribute('hidden', '');");
        page.Eval("n.hidden").GetBoolean().ShouldBeTrue();
        page.Run("n.removeAttribute('hidden');");
        page.Eval("n.hidden").GetBoolean().ShouldBeFalse();
        page.Run("n.hidden = true;");
        page.Eval("n.getAttribute('hidden')").GetString().ShouldBe(string.Empty);
        page.Run("n.appendChild(document.createElement('b')); n.textContent = '';");
        page.Eval("n.children.length").GetInt32().ShouldBe(0);
    }
}
