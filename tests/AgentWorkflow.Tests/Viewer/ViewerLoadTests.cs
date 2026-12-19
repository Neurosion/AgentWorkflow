using System.Text;
using System.Text.Json;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Flows;
using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// viewer/viewer-load.js run in Jint with a fake fetch and a fake File: address rules, size cap, query read and write.
public sealed class ViewerLoadTests
{
    private const string Base = "https://user.github.io/AgentWorkflow/viewer/";
    private const string SchemeProblem = "only http and https addresses can be loaded.";
    private const string FetchProblem = "the address could not be fetched (offline, or the site does not allow cross-origin reads).";
    private const string SizeProblem = "larger than 5 MB.";
    private const string ReadProblem = "the content could not be read.";
    private const int Cap = 5242880;

    private const string Prelude = """
        var calls = [];
        var textCalls = 0;
        function resp(status, statusText, headers, body) {
          return {
            status: status, statusText: statusText,
            headers: { get: function (n) { var k = String(n).toLowerCase(); for (var h in headers) { if (h.toLowerCase() === k) return headers[h]; } return null; } },
            text: function () { textCalls++; return Promise.resolve(body); }
          };
        }
        function unreadable(status) {
          return { status: status, statusText: 'OK', headers: { get: function () { return null; } }, text: function () { return Promise.reject(new Error('x')); } };
        }
        function fake(r) {
          return function (url, init) { calls.push({ url: url, init: init }); return r instanceof Error ? Promise.reject(r) : Promise.resolve(r); };
        }
        function file(name, size, body) {
          return { name: name, size: size, text: function () { textCalls++; return body === null ? Promise.reject(new Error('x')) : Promise.resolve(body); } };
        }
        """;

    private static JsHost Host()
    {
        var host = new JsHost("export-model.js", "viewer-load.js");
        host.Run(Prelude);
        return host;
    }

    private static string Q(string text) => JsHost.Literal(text);

    private static JsonElement Fetch(JsHost host, string address, string response, string baseHref = Base, string? max = null) =>
        host.EvalAsync($"AwLoad.fetchText({Q(address)}, {Q(baseHref)}, fake({response}){(max is null ? "" : ", " + max)})");

    private static string Problem(JsonElement result) => result.GetProperty("error").GetProperty("problem").GetString()!;

    private static string Source(JsonElement result) => result.GetProperty("error").GetProperty("source").GetString()!;

    private static bool Ok(JsonElement result) => result.GetProperty("ok").GetBoolean();

    private static int Calls(JsHost host) => host.Eval("calls.length").GetInt32();

    private static int TextCalls(JsHost host) => host.Eval("textCalls").GetInt32();

    private const string Ok200 = "resp(200, 'OK', {}, '{}')";

    // TC19
    [Theory]
    [InlineData("https://example.org/k.json", "card", "doing")]
    [InlineData("https://example.org/k.json", null, null)]
    [InlineData(null, "card", "doing")]
    [InlineData("https://a.b/c?d=1&e=2#f+g", "a&b=c#d", "x y+z%é")]
    public void Query_round_trips(string? url, string? type, string? state)
    {
        var host = Host();
        string Js(string? v) => v is null ? "undefined" : Q(v);
        var read = host.Eval($"AwLoad.readQuery(AwLoad.writeQuery('', {{ url: {Js(url)}, type: {Js(type)}, state: {Js(state)} }}))");

        var expected = new Dictionary<string, string>();
        if (url is not null) expected["url"] = url;
        if (type is not null) expected["type"] = type;
        if (state is not null) expected["state"] = state;
        read.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!).ShouldBe(expected);
    }

    // TC19
    [Fact]
    public void WriteQuery_drops_absent_keys_keeps_unknown_and_writes_each_key_once()
    {
        var host = Host();
        host.Eval("AwLoad.writeQuery('?other=1&url=x', { type: 't' })").GetString().ShouldBe("?other=1&type=t");
        host.Eval("AwLoad.writeQuery('?url=a&url=b', { url: 'c' })").GetString().ShouldBe("?url=c");
        host.Eval("AwLoad.writeQuery('?state=s&z=9&type=t', { state: 'q', url: 'u' })").GetString().ShouldBe("?z=9&url=u&state=q");
        host.Eval("AwLoad.writeQuery('?url=a', {})").GetString().ShouldBe("");
    }

    // TC20
    [Theory]
    [InlineData("", "{}")]
    [InlineData("?", "{}")]
    [InlineData("url=a", """{"url":"a"}""")]
    [InlineData("?url=a&url=b", """{"url":"a"}""")]
    [InlineData("?url=&type=t", """{"type":"t"}""")]
    [InlineData("?url=a%20b+c", """{"url":"a b c"}""")]
    [InlineData("?url=%E0%A4%A", "{}")]
    [InlineData("?url=a=b&other=1", """{"url":"a=b"}""")]
    public void ReadQuery_forms(string search, string expected)
    {
        var host = Host();
        JsonSerializer.Serialize(host.Eval($"AwLoad.readQuery({Q(search)})")).ShouldBe(expected);
    }

    // TC21
    [Theory]
    [InlineData("../workflows/kanban.json", "https://user.github.io/AgentWorkflow/workflows/kanban.json")]
    [InlineData("./k.json", "https://user.github.io/AgentWorkflow/viewer/k.json")]
    [InlineData("k.json", "https://user.github.io/AgentWorkflow/viewer/k.json")]
    public void Relative_address_resolves_against_the_viewer_page(string address, string expected)
    {
        var host = Host();
        var result = Fetch(host, address, Ok200);

        Ok(result).ShouldBeTrue();
        result.GetProperty("source").GetString().ShouldBe(address);
        Calls(host).ShouldBe(1);
        host.Eval("calls[0].url").GetString().ShouldBe(expected);
    }

    // TC22
    [Fact]
    public void Fetch_sends_one_credential_free_referrer_free_request()
    {
        var host = Host();
        Fetch(host, "https://example.org/k.json", Ok200);

        Calls(host).ShouldBe(1);
        host.Eval("Object.keys(calls[0].init).sort()").EnumerateArray().Select(e => e.GetString()).ShouldBe(["credentials", "redirect", "referrerPolicy"]);
        host.Eval("calls[0].init.credentials").GetString().ShouldBe("omit");
        host.Eval("calls[0].init.referrerPolicy").GetString().ShouldBe("no-referrer");
        host.Eval("calls[0].init.redirect").GetString().ShouldBe("follow");
    }

    // TC22 (no retry after a rejection or a 404)
    [Theory]
    [InlineData("new TypeError('Failed to fetch')")]
    [InlineData("resp(404, 'Not Found', {}, '')")]
    public void Failed_fetch_is_not_retried(string response)
    {
        var host = Host();
        Fetch(host, "https://example.org/k.json", response);

        Calls(host).ShouldBe(1);
    }

    // TC23
    [Fact]
    public void Fetched_and_picked_exports_parse_to_the_same_workflow()
    {
        var text = WorkflowExportTests.Export(Path.Combine(SourceTree.Root, "samples", "kanban.workflow.yaml"));
        var host = Host();
        host.Run($"var body = {Q(text)};");
        var fetched = host.EvalAsync("AwLoad.fetchText('https://example.org/kanban.json', 'https://x/v/', fake(resp(200, 'OK', {}, body))).then(function (r) { return AwExport.parse(r.text, r.source); })");
        var size = Encoding.UTF8.GetByteCount(text);
        var picked = host.EvalAsync($"AwLoad.readFile(file('kanban.json', {size}, body)).then(function (r) {{ return AwExport.parse(r.text, r.source); }})");

        fetched.GetProperty("ok").GetBoolean().ShouldBeTrue();
        JsonSerializer.Serialize(picked.GetProperty("workflow")).ShouldBe(JsonSerializer.Serialize(fetched.GetProperty("workflow")));
    }

    // TC24
    [Theory]
    [InlineData("ftp://h/x.json")]
    [InlineData("javascript:alert(1)")]
    [InlineData("JAVASCRIPT:alert(1)")]
    [InlineData("data:application/json,{}")]
    [InlineData("file:///C:/x.json")]
    [InlineData("blob:https://example.org/0b6e")]
    public void Non_http_schemes_are_refused_without_a_request(string address)
    {
        var host = Host();
        var result = Fetch(host, address, Ok200, "https://user.github.io/viewer/");

        Ok(result).ShouldBeFalse();
        Problem(result).ShouldBe(SchemeProblem);
        Source(result).ShouldBe(address);
        Calls(host).ShouldBe(0);
    }

    // TC24
    [Fact]
    public void Scheme_letter_case_is_accepted()
    {
        var host = Host();
        var result = Fetch(host, "HTTP://example.org/k.json", Ok200);

        Ok(result).ShouldBeTrue();
        Calls(host).ShouldBe(1);
    }

    // TC25
    [Theory]
    [InlineData("http://example.org/k.json")]
    [InlineData("https://example.org/k.json")]
    public void Rejected_fetch_gives_one_fixed_message(string address)
    {
        var host = Host();
        var result = Fetch(host, address, "new TypeError('Failed to fetch')");

        Ok(result).ShouldBeFalse();
        Problem(result).ShouldBe(FetchProblem);
        Source(result).ShouldBe(address);
    }

    // TC26
    [Theory]
    [InlineData(404, "Not Found", "the server answered 404 Not Found.")]
    [InlineData(500, "Internal Server Error", "the server answered 500 Internal Server Error.")]
    [InlineData(404, "", "the server answered 404.")]
    [InlineData(199, "x", "the server answered 199 x.")]
    [InlineData(300, "Multiple Choices", "the server answered 300 Multiple Choices.")]
    public void Status_outside_2xx_is_refused_without_reading_the_body(int status, string statusText, string expected)
    {
        var host = Host();
        var result = Fetch(host, "https://example.org/k.json", $"resp({status}, {Q(statusText)}, {{}}, '{{}}')");

        Ok(result).ShouldBeFalse();
        Problem(result).ShouldBe(expected);
        TextCalls(host).ShouldBe(0);
    }

    // TC26
    [Fact]
    public void Status_204_passes_and_its_empty_body_is_not_JSON()
    {
        var host = Host();
        var fetched = Fetch(host, "https://example.org/k.json", "resp(204, '', {}, '')");

        Ok(fetched).ShouldBeTrue();
        fetched.GetProperty("text").GetString().ShouldBe("");
        var parsed = host.Eval("AwExport.parse('', 'https://example.org/k.json')");
        Problem(parsed).ShouldStartWith("not JSON: ");
    }

    // TC27
    [Fact]
    public void Content_length_over_the_cap_is_refused_without_reading_the_body()
    {
        var host = Host();
        var result = Fetch(host, "https://example.org/k.json", $"resp(200, 'OK', {{ 'Content-Length': '{Cap + 1}' }}, '{{}}')");

        Problem(result).ShouldBe(SizeProblem);
        TextCalls(host).ShouldBe(0);
    }

    // TC27
    [Theory]
    [InlineData("5242880")]
    [InlineData("abc")]
    public void Content_length_at_the_cap_or_unreadable_is_accepted(string length)
    {
        var host = Host();
        var result = Fetch(host, "https://example.org/k.json", $"resp(200, 'OK', {{ 'content-length': '{length}' }}, '{{}}')");

        Ok(result).ShouldBeTrue();
        TextCalls(host).ShouldBe(1);
    }

    // TC28
    [Theory]
    [InlineData(Cap, true)]
    [InlineData(Cap + 1, false)]
    public void Body_length_is_checked_against_the_cap(int chars, bool accepted)
    {
        var host = Host();
        var plain = Fetch(host, "https://example.org/k.json", $"resp(200, 'OK', {{}}, 'a'.repeat({chars}))");
        var lying = Fetch(host, "https://example.org/k.json", $"resp(200, 'OK', {{ 'Content-Length': '100' }}, 'a'.repeat({chars}))");

        Ok(plain).ShouldBe(accepted);
        Ok(lying).ShouldBe(accepted);
        if (!accepted) Problem(plain).ShouldBe(SizeProblem);
    }

    // TC28
    [Fact]
    public void Body_counts_utf16_units_but_header_counts_bytes()
    {
        var host = Host();
        var noHeader = Fetch(host, "https://example.org/k.json", "resp(200, 'OK', {}, '\\u20ac'.repeat(2000000))");
        var before = TextCalls(host);
        var header = Fetch(host, "https://example.org/k.json", "resp(200, 'OK', { 'Content-Length': '6000000' }, '\\u20ac'.repeat(2000000))");

        Ok(noHeader).ShouldBeTrue();
        Ok(header).ShouldBeFalse();
        Problem(header).ShouldBe(SizeProblem);
        TextCalls(host).ShouldBe(before);
    }

    // TC28
    [Fact]
    public void Custom_cap_applies_to_the_body()
    {
        var host = Host();
        var result = Fetch(host, "https://example.org/k.json", "resp(200, 'OK', {}, 'a'.repeat(11))", max: "10");

        Problem(result).ShouldBe(SizeProblem);
    }

    // TC29
    [Theory]
    [InlineData("k.json", 5242881)]
    [InlineData("euro.json", 6000000)]
    public void File_over_the_cap_is_refused_without_reading_it(string name, int size)
    {
        var host = Host();
        var result = host.EvalAsync($"AwLoad.readFile(file({Q(name)}, {size}, '{{}}'))");

        Ok(result).ShouldBeFalse();
        Problem(result).ShouldBe(SizeProblem);
        Source(result).ShouldBe(name);
        TextCalls(host).ShouldBe(0);
    }

    // TC29
    [Fact]
    public void File_at_a_custom_cap_is_accepted()
    {
        var host = Host();
        var result = host.EvalAsync("AwLoad.readFile(file('k.json', 10, '{}'), 10)");

        Ok(result).ShouldBeTrue();
        result.GetProperty("source").GetString().ShouldBe("k.json");
    }

    // TC29
    [Fact]
    public void File_that_cannot_be_read_gives_a_problem()
    {
        var host = Host();
        var result = host.EvalAsync("AwLoad.readFile(file('k.json', 1, null))");

        Ok(result).ShouldBeFalse();
        Problem(result).ShouldBe(ReadProblem);
        Source(result).ShouldBe("k.json");
    }

    // TC26
    [Fact]
    public void Fetched_body_that_cannot_be_read_gives_a_problem()
    {
        var host = Host();
        var result = Fetch(host, "https://example.org/k.json", "unreadable(200)");

        Ok(result).ShouldBeFalse();
        Problem(result).ShouldBe(ReadProblem);
        Source(result).ShouldBe("https://example.org/k.json");
        result.TryGetProperty("text", out _).ShouldBeFalse();
    }

    // TC29
    [Fact]
    public void File_name_is_the_source_verbatim()
    {
        var host = Host();
        var result = host.EvalAsync("AwLoad.readFile(file('D:\\\\work\\\\x\\\\k.json', 2, '{}'))");

        result.GetProperty("source").GetString().ShouldBe("D:\\work\\x\\k.json");
    }

    // TC30
    [Fact]
    public void Success_has_exactly_ok_text_and_source()
    {
        var host = Host();
        var fetched = Fetch(host, "https://example.org/k.json", "resp(200, 'OK', {}, 'body')");
        var picked = host.EvalAsync("AwLoad.readFile(file('k.json', 4, 'body'))");

        fetched.EnumerateObject().Select(p => p.Name).Order().ShouldBe(["ok", "source", "text"]);
        picked.EnumerateObject().Select(p => p.Name).Order().ShouldBe(["ok", "source", "text"]);
        fetched.GetProperty("text").GetString().ShouldBe("body");
    }

    // TC30
    [Theory]
    [InlineData("ftp://h/x.json", "Ok200")]
    [InlineData("https://h/x.json", "new TypeError('Failed to fetch')")]
    [InlineData("https://h/x.json", "resp(404, 'Not Found', {}, '')")]
    [InlineData("https://h/x.json", "resp(200, 'OK', { 'Content-Length': '5242881' }, '')")]
    public void Failure_has_exactly_ok_and_error(string address, string response)
    {
        var host = Host();
        var result = Fetch(host, address, response == "Ok200" ? Ok200 : response);

        result.EnumerateObject().Select(p => p.Name).Order().ShouldBe(["error", "ok"]);
        result.GetProperty("error").EnumerateObject().Select(p => p.Name).Order().ShouldBe(["problem", "source"]);
    }

    // TC31
    [Theory]
    [InlineData("https://example.org/a/k.json?v=2")]
    [InlineData("http://example.org:8080/k.json")]
    public void Absolute_address_ignores_the_base(string address)
    {
        var host = Host();
        Fetch(host, address, Ok200);

        Calls(host).ShouldBe(1);
        host.Eval("calls[0].url").GetString().ShouldBe(address);
    }
}
