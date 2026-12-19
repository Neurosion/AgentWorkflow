using System.Text.Json;
using AgentWorkflow.Tests.Architecture;
using Jint;

namespace AgentWorkflow.Tests.Viewer;

// One Jint engine per host, running the viewer's classic scripts from `viewer/` the way a page loads them: in order, one global each.
internal sealed class JsHost
{
    private readonly Engine _engine = new();

    public JsHost(params string[] scripts)
    {
        InstallUrlShim();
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
        var state = _engine.Evaluate("__settled.state").ToString();
        if (state != "resolved") throw new InvalidOperationException($"Promise {state}: {_engine.Evaluate("__settled.json")}");
        var json = _engine.Evaluate("__settled.json").ToString();
        return JsonDocument.Parse(json is "undefined" ? "null" : json).RootElement;
    }
}
