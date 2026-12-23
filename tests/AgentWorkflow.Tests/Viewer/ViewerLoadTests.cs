using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    private const int Chunk = 65536;
    private const string Address = "https://example.org/k.json";

    // The fake stream never looks at the cap: it hands out chunks until its source ends and records what the viewer did.
    private const string Prelude = """
        var calls = [];
        var textCalls = 0;
        var stats = { getReaderCalls: 0, reads: 0, readsAfterCancel: 0, pulled: 0, readerCancelled: false, bodyCancelled: false };
        var enc = new TextEncoder();
        function bytes() { return Uint8Array.from(Array.prototype.slice.call(arguments)); }
        // Chunks of `size` bytes cycling `pattern` for `middle` bytes, after an optional head chunk and before an optional tail chunk; built lazily from one buffer.
        function filled(middle, size, pattern, head, tail) {
          var full = new Uint8Array(size);
          for (var j = 0; j < size; j++) full[j] = pattern[j % pattern.length];
          var lead = head ? 1 : 0;
          var n = Math.ceil(middle / size);
          return function (i) {
            if (head && i === 0) return head;
            var k = i - lead;
            if (k < n) return k === n - 1 && middle % size !== 0 ? full.subarray(0, middle % size) : full;
            if (tail && k === n) return tail;
            return null;
          };
        }
        // source: an array of Uint8Array chunks, or a function(i) giving chunk i or null at the end.
        function stream(source, opts) {
          opts = opts || {};
          var i = 0;
          var next = typeof source === 'function' ? source : function (k) { return k < source.length ? source[k] : null; };
          var reader = {
            read: function () {
              stats.reads++;
              if (stats.readerCancelled) stats.readsAfterCancel++;
              if (opts.failAfter === i) return Promise.reject(new Error('x'));
              var chunk = next(i);
              if (chunk === null) return Promise.resolve({ done: true, value: undefined });
              i++;
              stats.pulled += chunk.byteLength;
              return Promise.resolve({ done: false, value: chunk });
            },
            cancel: function () { stats.readerCancelled = true; return opts.cancelRejects ? Promise.reject(new Error('c')) : Promise.resolve(); }
          };
          return {
            getReader: function () { stats.getReaderCalls++; return reader; },
            cancel: function () { stats.bodyCancelled = true; return opts.cancelRejects ? Promise.reject(new Error('c')) : Promise.resolve(); }
          };
        }
        // body: a string (one UTF-8 chunk), null (no body), or a chunk source for stream().
        function resp(status, statusText, headers, body, opts) {
          return {
            status: status, statusText: statusText,
            headers: { get: function (n) { var k = String(n).toLowerCase(); for (var h in headers) { if (h.toLowerCase() === k) return headers[h]; } return null; } },
            body: body === null ? null : stream(typeof body === 'string' ? [enc.encode(body)] : body, opts),
            text: function () { throw new Error('text() used'); }
          };
        }
        function unreadable(status) { return resp(status, 'OK', {}, [], { failAfter: 0 }); }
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

    private static long Stat(JsHost host, string name) => host.Eval($"stats.{name}").GetInt64();

    private static bool Flag(JsHost host, string name) => host.Eval($"stats.{name}").GetBoolean();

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

    // F11
    [Theory]
    [InlineData("v1")]
    [InlineData("no-source")]
    public void Fetched_and_picked_refusals_give_the_same_message(string row)
    {
        var doc = JsonNode.Parse(File.ReadAllText(Path.Combine(SourceTree.Root, "tests", "fixtures", "workflow-viewer", "minimal.json")))!;
        if (row == "v1") doc["formatVersion"] = 1;
        else doc.AsObject().Remove("source");
        var text = doc.ToJsonString();
        var host = Host();
        host.Run($"var body = {Q(text)};");
        var fetched = host.EvalAsync("AwLoad.fetchText('https://example.org/k.json', 'https://x/v/', fake(resp(200, 'OK', {}, body))).then(function (r) { return AwExport.parse(r.text, r.source); })");
        var picked = host.EvalAsync($"AwLoad.readFile(file('k.json', {Encoding.UTF8.GetByteCount(text)}, body)).then(function (r) {{ return AwExport.parse(r.text, r.source); }})");

        Ok(fetched).ShouldBeFalse();
        Ok(picked).ShouldBeFalse();
        Problem(picked).ShouldBe(Problem(fetched));
        Problem(fetched).ShouldBe(row == "v1"
            ? "export format version 1 is not supported (this viewer reads 2). Export the workflow again with aw export-workflow."
            : "source: is required.");
    }

    // F13: two-byte characters in the source count as bytes toward the cap.
    [Theory]
    [InlineData(Cap, true)]
    [InlineData(Cap + 1, false)]
    public void A_v2_export_with_two_byte_source_text_is_judged_by_its_bytes(int size, bool accepted)
    {
        var template = File.ReadAllText(Path.Combine(SourceTree.Root, "tests", "fixtures", "workflow-viewer", "minimal.json")).Replace("id: minimal\\n", "@");
        var room = size - (Encoding.UTF8.GetByteCount(template) - 1);
        var text = template.Replace("@", new string('\u00e9', room / 2) + new string('a', room % 2));
        Encoding.UTF8.GetByteCount(text).ShouldBe(size);
        var host = Host();
        host.Run($"var body = {Q(text)};");

        var picked = host.EvalAsync($"AwLoad.readFile(file('k.json', {size}, body)).then(function (r) {{ return r.ok ? AwExport.parse(r.text, r.source) : r; }})");
        var fetched = host.EvalAsync($"AwLoad.fetchText({Q(Address)}, {Q(Base)}, fake(resp(200, 'OK', {{ 'Content-Length': '{size}' }}, body))).then(function (r) {{ return r.ok ? AwExport.parse(r.text, r.source) : r; }})");

        Ok(picked).ShouldBe(accepted);
        Ok(fetched).ShouldBe(accepted);
        if (!accepted)
        {
            Problem(picked).ShouldBe(SizeProblem);
            Problem(fetched).ShouldBe(SizeProblem);
        }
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
        Stat(host, "getReaderCalls").ShouldBe(0);
    }

    // TC26
    [Fact]
    public void Status_204_passes_and_its_empty_body_is_not_JSON()
    {
        var host = Host();
        var fetched = Fetch(host, "https://example.org/k.json", "resp(204, '', {}, null)");

        Ok(fetched).ShouldBeTrue();
        fetched.GetProperty("text").GetString().ShouldBe("");
        var parsed = host.Eval("AwExport.parse('', 'https://example.org/k.json')");
        Problem(parsed).ShouldStartWith("not JSON: ");
    }

    // TC27 / TC46
    [Theory]
    [InlineData("6000000")]
    [InlineData("5242881")]
    public void Content_length_over_the_cap_is_refused_without_reading_the_body(string length)
    {
        var host = Host();
        var result = Fetch(host, Address, $"resp(200, 'OK', {{ 'Content-Length': '{length}' }}, filled(6000000, {Chunk}, [0x20]))");

        Ok(result).ShouldBeFalse();
        Problem(result).ShouldBe(SizeProblem);
        Source(result).ShouldBe(Address);
        Stat(host, "getReaderCalls").ShouldBe(0);
        Stat(host, "pulled").ShouldBe(0);
        Flag(host, "bodyCancelled").ShouldBeTrue();
    }

    // TC27
    [Theory]
    [InlineData("5242880")]
    [InlineData("abc")]
    public void Content_length_at_the_cap_or_unreadable_is_accepted(string length)
    {
        var host = Host();
        var result = Fetch(host, Address, $"resp(200, 'OK', {{ 'content-length': '{length}' }}, '{{}}')");

        Ok(result).ShouldBeTrue();
        Stat(host, "getReaderCalls").ShouldBe(1);
        Flag(host, "readerCancelled").ShouldBeFalse();
    }

    // TC28
    [Theory]
    [InlineData(Cap, true, null)]
    [InlineData(Cap + 1, false, null)]
    [InlineData(Cap, true, "100")]
    [InlineData(Cap + 1, false, "100")]
    public void Body_length_is_checked_against_the_cap(int size, bool accepted, string? declared)
    {
        var host = Host();
        var headers = declared is null ? "{}" : $"{{ 'Content-Length': '{declared}' }}";
        var result = Fetch(host, Address, $"resp(200, 'OK', {headers}, filled({size}, {Chunk}, [0x61]))");

        Ok(result).ShouldBe(accepted);
        if (!accepted) Problem(result).ShouldBe(SizeProblem);
    }

    // TC28
    [Fact]
    public void Custom_cap_applies_to_the_body()
    {
        var host = Host();
        var result = Fetch(host, Address, "resp(200, 'OK', {}, 'a'.repeat(11))", max: "10");

        Problem(result).ShouldBe(SizeProblem);
    }

    // TC45
    [Fact]
    public void Stream_without_a_declared_size_stops_one_chunk_past_the_cap()
    {
        var host = Host();
        var result = Fetch(host, "https://example.org/big.json", $"resp(200, 'OK', {{}}, filled(8388608, {Chunk}, [0x20]))");

        Ok(result).ShouldBeFalse();
        Problem(result).ShouldBe(SizeProblem);
        Source(result).ShouldBe("https://example.org/big.json");
        Stat(host, "pulled").ShouldBe(Cap + Chunk);
        Stat(host, "reads").ShouldBe(81);
        Flag(host, "readerCancelled").ShouldBeTrue();
        Stat(host, "readsAfterCancel").ShouldBe(0);
    }

    // TC47
    [Fact]
    public void Two_byte_characters_are_counted_in_bytes_when_fetched()
    {
        var host = Host();
        var result = Fetch(host, Address, $"resp(200, 'OK', {{}}, filled(5400000, {Chunk}, [0xC3, 0xA9]))");

        Problem(result).ShouldBe(SizeProblem);
        Stat(host, "pulled").ShouldBeLessThanOrEqualTo(Cap + Chunk);
        Flag(host, "readerCancelled").ShouldBeTrue();
    }

    // TC47
    [Fact]
    public void Two_byte_characters_are_counted_in_bytes_when_picked()
    {
        var host = Host();
        var result = host.EvalAsync("AwLoad.readFile(file('e.json', 5400000, '\\u00e9'))");

        Problem(result).ShouldBe(SizeProblem);
        TextCalls(host).ShouldBe(0);
    }

    // TC47
    [Fact]
    public void Two_byte_characters_filling_the_cap_exactly_are_accepted()
    {
        var host = Host();
        var result = host.EvalAsync($$"""
            AwLoad.fetchText({{Q(Address)}}, {{Q(Base)}}, fake(resp(200, 'OK', {}, filled({{Cap}}, {{Chunk}}, [0xC3, 0xA9]))))
              .then(function (r) { return { ok: r.ok, length: r.text.length, same: r.text === '\u00e9'.repeat({{Cap / 2}}) }; })
            """);

        result.GetProperty("ok").GetBoolean().ShouldBeTrue();
        result.GetProperty("length").GetInt32().ShouldBe(Cap / 2);
        result.GetProperty("same").GetBoolean().ShouldBeTrue();
    }

    // TC47
    [Fact]
    public void One_byte_past_the_cap_after_two_byte_characters_is_refused()
    {
        var host = Host();
        var result = Fetch(host, Address, $"resp(200, 'OK', {{}}, filled({Cap}, {Chunk}, [0xC3, 0xA9], null, bytes(0x61)))");

        Problem(result).ShouldBe(SizeProblem);
        Flag(host, "readerCancelled").ShouldBeTrue();
    }

    // TC48
    [Theory]
    [InlineData(Cap, "declared", true)]
    [InlineData(Cap, "none", true)]
    [InlineData(Cap, "picked", true)]
    [InlineData(Cap + 1, "declared", false)]
    [InlineData(Cap + 1, "none", false)]
    [InlineData(Cap + 1, "picked", false)]
    public void An_export_at_the_cap_loads_and_one_byte_more_is_refused_on_every_path(int size, string path, bool accepted)
    {
        var text = WorkflowExportTests.Export(Path.Combine(SourceTree.Root, "samples", "kanban.workflow.yaml"));
        var head = Encoding.UTF8.GetByteCount(text);
        var host = Host();
        host.Run($"var head = enc.encode({Q(text)}); var padded = {Q(text)} + ' '.repeat({size - head});");
        var load = path switch
        {
            "declared" => $"AwLoad.fetchText({Q(Address)}, {Q(Base)}, fake(resp(200, 'OK', {{ 'Content-Length': '{size}' }}, filled({size - head}, {Chunk}, [0x20], head))))",
            "none" => $"AwLoad.fetchText({Q(Address)}, {Q(Base)}, fake(resp(200, 'OK', {{}}, filled({size - head}, {Chunk}, [0x20], head))))",
            _ => $"AwLoad.readFile(file('k.json', {size}, padded))",
        };

        var result = host.EvalAsync($$"""
            {{load}}.then(function (r) {
              return { ok: r.ok, same: r.ok && r.text === padded, parsed: r.ok && AwExport.parse(r.text, r.source).ok, problem: r.ok ? null : r.error.problem };
            })
            """);

        result.GetProperty("ok").GetBoolean().ShouldBe(accepted);
        if (accepted)
        {
            result.GetProperty("same").GetBoolean().ShouldBeTrue();
            result.GetProperty("parsed").GetBoolean().ShouldBeTrue();
            return;
        }

        result.GetProperty("problem").GetString().ShouldBe(SizeProblem);
        switch (path)
        {
            case "declared": Stat(host, "getReaderCalls").ShouldBe(0); break;
            case "none": Flag(host, "readerCancelled").ShouldBeTrue(); break;
            default: TextCalls(host).ShouldBe(0); break;
        }
    }

    // TC49
    [Theory]
    [InlineData("[bytes(0x22, 0xC3), bytes(0xA9, 0x22)]", "\"\u00e9\"", 3)]
    [InlineData("[bytes(0xE2), bytes(0x82, 0xAC)]", "\u20ac", 1)]
    [InlineData("[bytes(0xF0), bytes(0x9F, 0x98), bytes(0x80)]", "\ud83d\ude00", 2)]
    public void Multibyte_characters_split_across_chunks_decode_whole(string chunks, string expected, int length)
    {
        var host = Host();
        var result = Fetch(host, Address, $"resp(200, 'OK', {{}}, {chunks})");

        Ok(result).ShouldBeTrue();
        var text = result.GetProperty("text").GetString()!;
        text.ShouldBe(expected);
        text.Length.ShouldBe(length);
        text.ShouldNotContain('\uFFFD');
    }

    // TC50
    [Fact]
    public void A_single_chunk_over_the_cap_is_refused_after_one_read()
    {
        var host = Host();
        var result = Fetch(host, Address, "resp(200, 'OK', {}, [new Uint8Array(6000000)])");

        Problem(result).ShouldBe(SizeProblem);
        Stat(host, "reads").ShouldBe(1);
        Flag(host, "readerCancelled").ShouldBeTrue();
    }

    // TC51
    [Fact]
    public void Exactly_the_cap_in_chunks_is_read_to_the_end_without_cancel()
    {
        var host = Host();
        var result = Fetch(host, Address, $"resp(200, 'OK', {{}}, filled({Cap}, {Chunk}, [0x20]))");

        Ok(result).ShouldBeTrue();
        result.GetProperty("text").GetString()!.Length.ShouldBe(Cap);
        Flag(host, "readerCancelled").ShouldBeFalse();
        Stat(host, "reads").ShouldBe(81);
    }

    // TC51
    [Fact]
    public void One_byte_more_than_the_cap_in_chunks_is_cancelled()
    {
        var host = Host();
        var result = Fetch(host, Address, $"resp(200, 'OK', {{}}, filled({Cap}, {Chunk}, [0x20], null, bytes(0x20)))");

        Problem(result).ShouldBe(SizeProblem);
        Flag(host, "readerCancelled").ShouldBeTrue();
        Stat(host, "readsAfterCancel").ShouldBe(0);
    }

    // TC53
    [Fact]
    public void A_read_that_fails_midway_gives_the_read_problem()
    {
        var host = Host();
        var result = Fetch(host, Address, "resp(200, 'OK', {}, [bytes(0x7B), bytes(0x7D), bytes(0x20)], { failAfter: 2 })");

        Ok(result).ShouldBeFalse();
        Problem(result).ShouldBe(ReadProblem);
        Source(result).ShouldBe(Address);
    }

    // TC54
    [Theory]
    [InlineData("declared")]
    [InlineData("stream")]
    public void A_cancel_that_rejects_does_not_change_the_result(string path)
    {
        var host = Host();
        var response = path == "declared"
            ? "resp(200, 'OK', { 'Content-Length': '6000000' }, [bytes(0x7B)], { cancelRejects: true })"
            : $"resp(200, 'OK', {{}}, filled(6000000, {Chunk}, [0x20]), {{ cancelRejects: true }})";
        var result = Fetch(host, Address, response);

        Problem(result).ShouldBe(SizeProblem);
    }

    // TC55
    [Fact]
    public void A_null_body_reads_as_empty_text()
    {
        var host = Host();
        var result = Fetch(host, Address, "resp(200, 'OK', {}, null)");

        Ok(result).ShouldBeTrue();
        result.GetProperty("text").GetString().ShouldBe("");
    }

    // TC55
    [Fact]
    public void A_null_body_with_a_declared_size_over_the_cap_is_refused()
    {
        var host = Host();
        var result = Fetch(host, Address, "resp(200, 'OK', { 'Content-Length': '6000000' }, null)");

        Problem(result).ShouldBe(SizeProblem);
    }

    // TC56
    [Fact]
    public void A_leading_byte_order_mark_is_dropped_and_invalid_bytes_are_replaced()
    {
        var host = Host();
        var bom = Fetch(host, Address, "resp(200, 'OK', {}, [bytes(0xEF, 0xBB, 0xBF, 0x7B, 0x7D)])");
        var invalid = Fetch(Host(), Address, "resp(200, 'OK', {}, [bytes(0x61, 0xFF, 0x62)])");

        bom.GetProperty("text").GetString().ShouldBe("{}");
        invalid.GetProperty("text").GetString().ShouldBe("a\uFFFDb");
    }

    // TC56
    [Fact]
    public void Zero_length_chunks_are_ignored()
    {
        var host = Host();
        var result = Fetch(host, Address, "resp(200, 'OK', {}, [new Uint8Array(0), bytes(0x7B), new Uint8Array(0), bytes(0x7D)])");

        result.GetProperty("text").GetString().ShouldBe("{}");
    }

    // TC56
    [Fact]
    public void A_custom_cap_stops_within_one_chunk()
    {
        var host = Host();
        var result = Fetch(host, Address, "resp(200, 'OK', {}, [bytes(1, 2, 3, 4), bytes(1, 2, 3, 4), bytes(1, 2, 3)])", max: "10");

        Problem(result).ShouldBe(SizeProblem);
        Stat(host, "pulled").ShouldBeLessThanOrEqualTo(14);
        Stat(host, "readsAfterCancel").ShouldBe(0);
    }

    // TC56
    [Theory]
    [InlineData(5, true)]
    [InlineData(4, false)]
    public void The_byte_order_mark_counts_toward_the_cap(int max, bool accepted)
    {
        var host = Host();
        var result = Fetch(host, Address, "resp(200, 'OK', {}, [bytes(0xEF, 0xBB, 0xBF, 0x7B, 0x7D)])", max: max.ToString());

        Ok(result).ShouldBe(accepted);
    }

    // TC57
    [Fact]
    public void The_source_never_calls_text_on_a_response()
    {
        var source = File.ReadAllText(Path.Combine(SourceTree.Root, "viewer", "viewer-load.js"));

        source.ShouldNotContain("response.text(");
        source.ShouldContain("file.text()");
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
