using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// The real viewer page in Jint: the scripts `viewer/index.html` names, in its order, on a small DOM stub.
// The elements that start hidden are read from the markup, so the stub follows the page.
internal sealed class ViewerPage
{
    private const string Origin = "https://host.example";
    private const string PagePath = "/viewer/index.html";
    private const string Shell = "viewer.js";

    private const string Stub = """
        (function () {
          function ClassList(node) {
            const read = () => (node.attrs.class || '').split(' ').filter(Boolean);
            const write = (list) => { node.attrs.class = list.join(' '); };
            this.contains = (name) => read().includes(name);
            this.add = (...names) => write([...new Set([...read(), ...names])]);
            this.remove = (...names) => write(read().filter((n) => !names.includes(n)));
            this.toggle = (name, force) => {
              const on = force === undefined ? !this.contains(name) : Boolean(force);
              if (on) this.add(name); else this.remove(name);
              return on;
            };
          }

          function Node(tag) {
            this.tag = tag;
            this.attrs = {};
            this.kids = [];
            this.parent = null;
            this.listeners = {};
            this.own = '';
            this.value = '';
            this.disabled = false;
            this.scrollTop = 0;
            this.scrollLeft = 0;
            this.clientWidth = 0;
            this.clientHeight = 0;
            this.classList = new ClassList(this);
          }

          const proto = Node.prototype;
          proto.setAttribute = function (k, v) { this.attrs[k] = String(v); };
          proto.getAttribute = function (k) { return k in this.attrs ? this.attrs[k] : null; };
          proto.removeAttribute = function (k) { delete this.attrs[k]; };
          proto.appendChild = function (child) { child.remove(); child.parent = this; this.kids.push(child); return child; };
          proto.append = function (...children) { for (const child of children) this.appendChild(child); };
          proto.removeChild = function (child) { this.kids.splice(this.kids.indexOf(child), 1); child.parent = null; return child; };
          proto.remove = function () { if (this.parent) this.parent.removeChild(this); };
          proto.addEventListener = function (type, listener) { (this.listeners[type] = this.listeners[type] || []).push(listener); };
          proto.removeEventListener = function (type, listener) { this.listeners[type] = (this.listeners[type] || []).filter((l) => l !== listener); };
          proto.fire = function (type, fields) {
            const event = Object.assign({ type, target: this, prevented: false, preventDefault() { this.prevented = true; }, stopPropagation() {} }, fields);
            for (const listener of (this.listeners[type] || []).slice()) listener(event);
            return event;
          };
          proto.click = function () { this.fire('click'); };
          proto.focus = function () {};
          proto.setPointerCapture = function () {};
          proto.querySelector = function () { return null; };
          proto.querySelectorAll = function () { return []; };
          proto.getBoundingClientRect = function () { return { left: 0, top: 0, right: 0, bottom: 0, width: 0, height: 0 }; };
          proto.find = function (test) {
            if (test(this)) return this;
            for (const child of this.kids) {
              const found = child.find(test);
              if (found) return found;
            }
            return null;
          };
          Object.defineProperty(proto, 'children', { get() { return this.kids; } });
          Object.defineProperty(proto, 'firstChild', { get() { return this.kids.length > 0 ? this.kids[0] : null; } });
          Object.defineProperty(proto, 'className', { get() { return this.attrs.class || ''; }, set(v) { this.attrs.class = String(v); } });
          Object.defineProperty(proto, 'hidden', {
            get() { return 'hidden' in this.attrs; },
            set(v) { if (v) this.attrs.hidden = ''; else delete this.attrs.hidden; },
          });
          Object.defineProperty(proto, 'textContent', {
            get() { return this.kids.length > 0 ? this.kids.map((k) => k.textContent).join('') : this.own; },
            set(v) { for (const child of this.kids) child.parent = null; this.kids = []; this.own = String(v); },
          });

          const ids = new Map();
          const byId = (id) => {
            if (!ids.has(id)) {
              const node = new Node('div');
              if (globalThis.__hiddenIds.includes(id)) node.hidden = true;
              ids.set(id, node);
              if (id === 'diagram') {
                node.namespaceURI = 'http://www.w3.org/2000/svg';
                node.parentElement = byId('map');
              }
            }
            return ids.get(id);
          };
          const textNode = (value) => { const node = new Node('#text'); node.own = String(value); return node; };

          const document = new Node('#document');
          document.body = new Node('body');
          document.getElementById = byId;
          document.createElement = (tag) => new Node(tag);
          document.createElementNS = (ns, tag) => new Node(tag);
          document.createTextNode = textNode;
          document.createDocumentFragment = () => new Node('#fragment');
          globalThis.document = document;
          globalThis.CSSStyleSheet = function () { this.replaceSync = function () {}; };
          URL.createObjectURL = () => 'blob:stub';
          URL.revokeObjectURL = () => {};

          globalThis.history = {
            replaceState(state, title, url) {
              const cut = url.indexOf('?');
              location.search = cut < 0 ? '' : url.slice(cut);
              location.href = location.origin + url;
            },
          };
          globalThis.__copied = [];
          globalThis.navigator = { clipboard: { writeText(text) { globalThis.__copied.push(text); } } };

          // fetch: routes are keyed by the last path segment; an unrouted address is rejected.
          const net = globalThis.__net = { routes: {}, calls: [], hold: false, waiting: [] };
          const respond = (route) => {
            const bytes = new TextEncoder().encode(route.body || '');
            let sent = false;
            const reader = {
              read() {
                const chunk = sent ? { done: true } : { done: false, value: bytes };
                sent = true;
                return Promise.resolve(chunk);
              },
              cancel() {},
            };
            return {
              status: route.status || 200,
              statusText: '',
              headers: { get: (name) => (name === 'content-length' && route.length ? String(route.length) : null) },
              body: { getReader: () => reader, cancel() {} },
            };
          };
          globalThis.fetch = (url) => {
            net.calls.push(url);
            const route = net.routes[url.split('?')[0].split('/').pop()];
            const answer = () => (route ? Promise.resolve(respond(route)) : Promise.reject(new TypeError('Failed to fetch')));
            if (!net.hold) return answer();
            return new Promise((resolve, reject) => net.waiting.push(() => answer().then(resolve, reject)));
          };
          net.release = () => { net.hold = false; net.waiting.splice(0).forEach((go) => go()); };

          globalThis.__reads = {};
          globalThis.__file = (name, body) => ({
            name,
            size: body.length,
            text() {
              globalThis.__reads[name] = (globalThis.__reads[name] || 0) + 1;
              return Promise.resolve(body);
            },
          });
        })();
        """;

    private readonly JsHost _host;

    private ViewerPage(JsHost host) => _host = host;

    private static string Read(string name) => File.ReadAllText(Path.Combine(SourceTree.Root, "viewer", name));

    private static string Markup => Read("index.html");

    // Ids whose start tag carries the `hidden` attribute (not a class or value that holds the word).
    private static string[] HiddenIds() =>
    [
        .. Regex.Matches(Markup, "<[a-z][^>]*>")
            .Select(m => m.Value)
            .Where(tag => Regex.IsMatch(Regex.Replace(tag, "\"[^\"]*\"", "\"\""), @"\shidden(\s|=|/|>)"))
            .Select(tag => Regex.Match(tag, "\\sid=\"([^\"]*)\""))
            .Where(id => id.Success)
            .Select(id => id.Groups[1].Value),
    ];

    private static string[] Scripts() => [.. Regex.Matches(Markup, "<script src=\"([^\"]*)\"").Select(m => m.Groups[1].Value)];

    // The stub and every script except the DOM shell: nothing has run on the page yet.
    public static ViewerPage Blank(string search = "")
    {
        var scripts = Scripts();
        scripts[^1].ShouldBe(Shell);
        var host = new JsHost(scripts[..^1]);
        host.Run($$"""
            globalThis.__hiddenIds = {{JsonSerializer.Serialize(HiddenIds())}};
            globalThis.location = { origin: '{{Origin}}', pathname: '{{PagePath}}', search: {{JsHost.Literal(search)}}, href: {{JsHost.Literal(Origin + PagePath + search)}} };
            """);
        host.Run(Stub);
        return new ViewerPage(host);
    }

    // Loads the page at `search`; `arrange` runs first, to route addresses or replace a global.
    public static ViewerPage Boot(string search = "", Action<ViewerPage>? arrange = null)
    {
        var page = Blank(search);
        arrange?.Invoke(page);
        page.Run(Read(Shell));
        return page;
    }

    public void Run(string statements)
    {
        _host.Run(statements);
        _host.Drain();
    }

    public JsonElement Eval(string expression) => _host.Eval(expression);

    private static string Node(string id) => $"document.getElementById({JsHost.Literal(id)})";

    public void Route(string name, string body) => Run($"__net.routes[{JsHost.Literal(name)}] = {{ body: {JsHost.Literal(body)} }};");

    public bool Hidden(string id) => Eval($"{Node(id)}.hidden").GetBoolean();

    public string Text(string id) => Eval($"{Node(id)}.textContent").GetString()!;

    public string Value(string id) => Eval($"{Node(id)}.value").GetString()!;

    public string Search => Eval("location.search").GetString()!;

    public int Fetches => Eval("__net.calls.length").GetInt32();

    public int Reads(string file) => Eval($"__reads[{JsHost.Literal(file)}] || 0").GetInt32();

    public bool DropTarget => Eval("document.body.classList.contains('drop-target')").GetBoolean();

    public void Release() => Run("__net.release();");

    public void Click(string id) => Run($"{Node(id)}.click();");

    public void Pick(string name, string body) => Run($"{Node("file")}.fire('change', {{ target: {{ files: [__file({JsHost.Literal(name)}, {JsHost.Literal(body)})], value: '' }} }});");

    // Fires a drag event on the document; true when the page called preventDefault.
    public bool Drag(string type, string? name = null, string? body = null)
    {
        var files = name is null ? "[]" : $"[__file({JsHost.Literal(name)}, {JsHost.Literal(body!)})]";
        Run($"globalThis.__event = document.fire({JsHost.Literal(type)}, {{ relatedTarget: null, dataTransfer: {{ files: {files} }} }});");
        return Eval("__event.prevented").GetBoolean();
    }

    public void LoadAddress(string address)
    {
        Run($"{Node("address")}.value = {JsHost.Literal(address)};");
        Click("load");
    }

    public void PressEnter(string address) => Run($"{Node("address")}.value = {JsHost.Literal(address)}; {Node("address")}.fire('keydown', {{ key: 'Enter' }});");

    public void WorkflowShown(string id)
    {
        Hidden("view").ShouldBeFalse("#view hidden");
        Text("wf-id").ShouldBe(id);
        Hidden("error").ShouldBeTrue($"#error: {Text("error")}");
    }
}
