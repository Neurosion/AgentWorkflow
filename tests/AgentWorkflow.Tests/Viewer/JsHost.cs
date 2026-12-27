using System.Text;
using System.Text.Json;
using AgentWorkflow.Tests.Architecture;
using Jint;
using Jint.Native;

namespace AgentWorkflow.Tests.Viewer;

// One Jint engine per host, running the viewer's classic scripts from `viewer/` the way a page loads them: in order, one global each.
internal sealed class JsHost
{
    private readonly Engine _engine = new();

    public JsHost(params string[] scripts)
    {
        InstallUrlShim();
        InstallTextShims();
        InstallTimerShim();
        foreach (var script in scripts.Length == 0 ? ["export-model.js"] : scripts)
        {
            _engine.Execute(File.ReadAllText(Path.Combine(SourceTree.Root, "viewer", script)), script);
        }
    }

    // Jint has no URL global: this shim covers `href`, `protocol` and the TypeError, backed by .NET Uri. WHATWG-only forms are manual checks.
    private void InstallUrlShim()
    {
        _engine.SetValue("__parseUrl", new Func<string, string?, string?>(ParseUrl));
        _engine.Execute("""
            (function (parse) {
              globalThis.URL = function URL(input, base) {
                var r = parse(String(input), base === undefined ? null : String(base));
                if (r === null) throw new TypeError('Invalid URL');
                var parsed = JSON.parse(r);
                this.href = parsed.href;
                this.protocol = parsed.protocol;
              };
            })(__parseUrl);
            delete globalThis.__parseUrl;
            """);
    }

    // Jint has no TextDecoder/TextEncoder: these shims are platform stand-ins backed by .NET UTF-8, with no size logic.
    // decode strips one leading BOM and turns invalid bytes into U+FFFD, as the browser default does.
    private void InstallTextShims()
    {
        _engine.SetValue("__decodeUtf8", new Func<JsValue, string>(DecodeUtf8));
        _engine.SetValue("__encodeUtf8", new Func<string, string>(EncodeUtf8));
        _engine.Execute("""
            (function (decodeUtf8, encodeUtf8) {
              globalThis.TextDecoder = function TextDecoder(label) {
                if (label !== undefined && String(label).toLowerCase() !== 'utf-8') throw new RangeError('unsupported label');
                this.decode = function (bytes) { return decodeUtf8(bytes); };
              };
              globalThis.TextEncoder = function TextEncoder() {
                this.encode = function (text) { return Uint8Array.from(JSON.parse(encodeUtf8(String(text)))); };
              };
            })(__decodeUtf8, __encodeUtf8);
            delete globalThis.__decodeUtf8;
            delete globalThis.__encodeUtf8;
            """);
    }

    // Jint has no timers or window and no window or console (ELK's GWT code reads `window.Map`): setTimeout queues the callback, and EvalAsync runs queued callbacks (in order, ignoring the delay) between job-queue drains.
    private void InstallTimerShim()
    {
        _engine.Execute("""
            globalThis.window = globalThis;
            globalThis.console = { log: function () {}, warn: function () {}, error: function () {} };
            globalThis.__timers = [];
            globalThis.setTimeout = function (fn) { globalThis.__timers.push(fn); return globalThis.__timers.length; };
            globalThis.__runTimers = function () {
              var due = globalThis.__timers; globalThis.__timers = [];
              due.forEach(function (fn) { fn(); });
              return due.length;
            };
            """);
    }

    private static string DecodeUtf8(JsValue bytes)
    {
        var raw = bytes.AsUint8Array();
        var start = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
        var result = Encoding.UTF8.GetString(raw, start, raw.Length - start);
        return result;
    }

    private static string EncodeUtf8(string text) => JsonSerializer.Serialize(Encoding.UTF8.GetBytes(text).Select(b => (int)b));

    private static string? ParseUrl(string input, string? baseHref)
    {
        Uri? result;
        if (baseHref is null)
        {
            if (!Uri.TryCreate(input, UriKind.Absolute, out result)) return null;
        }
        else if (!Uri.TryCreate(baseHref, UriKind.Absolute, out var baseUri) || !Uri.TryCreate(baseUri, input, out result))
        {
            return null;
        }

        return JsonSerializer.Serialize(new { href = result.AbsoluteUri, protocol = result.Scheme.ToLowerInvariant() + ":" });
    }

    // Runs pending jobs and queued timers until both are quiet.
    public void Drain()
    {
        _engine.Advanced.ProcessTasks();
        for (var turns = 0; turns < 100_000; turns++)
        {
            if (_engine.Evaluate("__runTimers()").AsNumber() == 0) return;
            _engine.Advanced.ProcessTasks();
        }

        throw new InvalidOperationException("Timers never went quiet.");
    }

    public static string Literal(string text) => JsonSerializer.Serialize(text);

    // Runs statements; later calls see the globals they set.
    public void Run(string statements) => _engine.Execute(statements);

    // Evaluates an expression and returns it as JSON (`undefined` becomes a JSON null).
    public JsonElement Eval(string expression)
    {
        var json = _engine.Evaluate($"JSON.stringify(({expression}))").ToString();
        return JsonDocument.Parse(json is "undefined" ? "null" : json).RootElement;
    }

    public JsonElement Parse(string text, string source = "x.json") => Eval($"AwExport.parse({Literal(text)}, {Literal(source)})");

    // Evaluates an expression that yields a promise, drives the job queue, and returns the resolved value as JSON.
    // A promise still pending afterwards, or rejected, fails the test.
    public JsonElement EvalAsync(string expression)
    {
        _engine.Execute($$"""
            globalThis.__settled = { state: 'pending' };
            ({{expression}}).then(
              function (v) { globalThis.__settled = { state: 'resolved', json: JSON.stringify(v) }; },
              function (e) { globalThis.__settled = { state: 'rejected', json: String(e) }; });
            """);
        _engine.Advanced.ProcessTasks();
        for (var turns = 0; turns < 100_000 && _engine.Evaluate("__settled.state").ToString() == "pending"; turns++)
        {
            if (_engine.Evaluate("__runTimers()").AsNumber() == 0) break;
            _engine.Advanced.ProcessTasks();
        }

        var state = _engine.Evaluate("__settled.state").ToString();
        if (state != "resolved") throw new InvalidOperationException($"Promise {state}: {_engine.Evaluate("__settled.json")}");
        var json = _engine.Evaluate("__settled.json").ToString();
        return JsonDocument.Parse(json is "undefined" ? "null" : json).RootElement;
    }
}
