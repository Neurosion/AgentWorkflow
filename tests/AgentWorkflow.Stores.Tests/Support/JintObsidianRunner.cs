using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.Obsidian;
using Jint;
using Jint.Native;
using Jint.Runtime;

namespace AgentWorkflow.Stores.Tests;

// IObsidianRunner that runs the generated JS in Jint against a fake `app.vault` (notes live in C#, so tests can edit them mid-script
// through Hook). Formats results like `obsidian eval`: "=> v" for a value, "Error: m" for a throw/rejection, nothing for undefined.
// Scripts run to completion one at a time, like the app's single JS thread.
public sealed class JintObsidianRunner : IObsidianRunner
{
    private const string FakeApp = """
        (() => {
          const dir = (p) => { const i = p.lastIndexOf('/'); return i < 0 ? '' : p.slice(0, i); };
          const mk = (p) => ({ path: p, name: p.slice(p.lastIndexOf('/') + 1), stat: { get mtime() { return __mtime(p); }, get size() { return __size(p); } } });
          const json = (j) => j === null ? undefined : JSON.parse(j);
          const metadataCache = {
            fileCache: new Proxy({}, { get: (_, p) => typeof p === 'string' ? json(__fileCache(p)) : undefined }),
            getFileCache(f) { __hook('getFileCache', f.path); return json(__metadata(f.path)) ?? null; },
          };
          const vault = {
            getAbstractFileByPath(p) { return __exists(p) ? mk(p) : __folderExists(p) ? { path: p, children: [] } : null; },
            async read(f) { __hook('read', f.path); if (!__exists(f.path)) throw new Error('ENOENT: ' + f.path); return __read(f.path); },
            async create(p, text) {
              __hook('create', p);
              if (__exists(p)) throw new Error('File already exists.');
              if (dir(p) !== '' && !__folderExists(dir(p))) throw new Error('ENOENT: no such file or directory, open ' + p);
              __write(p, text);
              return mk(p);
            },
            async createFolder(p) { __hook('createFolder', p); if (__folderExists(p)) throw new Error('Folder already exists.'); __mkdir(p); },
            async process(f, fn) {
              __hook('process', f.path);
              if (!__exists(f.path)) throw new Error('ENOENT: ' + f.path);
              const next = fn(__read(f.path));
              if (typeof next !== 'string') throw new Error('process callback must return a string');
              if (next !== __read(f.path)) __write(f.path, next);
              return next;
            },
            async delete(f) { __hook('delete', f && f.path); if (f && __exists(f.path)) __remove(f.path); },
            getMarkdownFiles() { return JSON.parse(__list()).map(mk); },
          };
          globalThis.app = __withCache ? { vault, metadataCache } : { vault };
          globalThis.alert = (m) => __alert(String(m));
        })();
        """;

    private readonly Jint.Engine _engine = new();
    private readonly Dictionary<string, string> _notes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _mtimes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Mtime, int Size)> _stats = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Mtime, int Size, string? Frontmatter)> _cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _frontmatterOverrides = new(StringComparer.Ordinal);
    private readonly HashSet<string> _folders = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private long _clock;

    // `metadataCache`: false runs the scripts against an app without app.metadataCache (an API the scripts must not rely on).
    public JintObsidianRunner(bool metadataCache = true)
    {
        _engine.SetValue("__withCache", metadataCache);
        _engine.SetValue("__size", new Func<string, int>(p => _stats.GetValueOrDefault(p).Size));
        _engine.SetValue("__fileCache", new Func<string, string?>(p => _cache.TryGetValue(p, out var c) ? $"{{\"mtime\":{c.Mtime},\"size\":{c.Size}}}" : null));
        _engine.SetValue("__metadata", new Func<string, string?>(p => _cache.TryGetValue(p, out var c) ? (c.Frontmatter is null ? "{}" : $"{{\"frontmatter\":{c.Frontmatter}}}") : null));
        _engine.SetValue("__exists", new Func<string, bool>(_notes.ContainsKey));
        _engine.SetValue("__folderExists", new Func<string, bool>(_folders.Contains));
        _engine.SetValue("__read", new Func<string, string>(p => _notes[p]));
        _engine.SetValue("__write", new Action<string, string>(Write));
        _engine.SetValue("__remove", new Action<string>(Remove));
        _engine.SetValue("__mkdir", new Action<string>(p => _folders.Add(p)));
        _engine.SetValue("__mtime", new Func<string, long>(p => _stats.GetValueOrDefault(p).Mtime));
        _engine.SetValue("__list", new Func<string>(() => System.Text.Json.JsonSerializer.Serialize(_notes.Keys.Order(StringComparer.Ordinal))));
        _engine.SetValue("__hook", new Action<string, string?>((op, path) => Hook?.Invoke(op, path)));
        _engine.SetValue("__alert", new Action<string>(m => Alerts.Add(m)));
        _engine.Execute(FakeApp);
    }

    // Called inside the fake vault before each operation ("read", "create", "createFolder", "process", "delete", "getFileCache"), mid-script.
    public Action<string, string?>? Hook { get; set; }

    public List<string> Codes { get; } = [];

    public List<string> Alerts { get; } = [];

    public string? Note(string path) => _notes.GetValueOrDefault(path);

    public IReadOnlyCollection<string> Paths => _notes.Keys;

    // An external edit (a human or another plugin) outside any script.
    public void Edit(string path, string text) => Write(path, text);

    public void AddFolder(string path) => _folders.Add(path);

    public void Remove(string path)
    {
        _notes.Remove(path);
        _mtimes.Remove(path);
        _stats.Remove(path);
        _cache.Remove(path);
    }

    // Like Obsidian's metadata cache, which re-indexes a note some time after it changes: while true, writes leave the cache as it was.
    public bool CacheLags { get; set; }

    // While true, a write leaves the file's stat (mtime, size) as the app last saw it.
    public bool StatLags { get; set; }

    // Brings the metadata cache up to date with every note.
    public void Index()
    {
        foreach (var path in _notes.Keys) Reindex(path);
    }

    // The frontmatter JSON Obsidian's own YAML parser would give for `path` (null = none), for typing that differs from YamlDotNet's.
    public void ParsesFrontmatterAs(string path, string? json)
    {
        _frontmatterOverrides[path] = json;
        Reindex(path);
    }


    private void Reindex(string path)
    {
        if (!_notes.TryGetValue(path, out var text)) return;
        var frontmatter = _frontmatterOverrides.TryGetValue(path, out var o) ? o : FakeFrontmatter.Json(text);
        _cache[path] = (_mtimes.GetValueOrDefault(path), text.Length, frontmatter);
    }

    public Task<Outcome<string>> Eval(string code, CancellationToken ct = default)
    {
        lock (_gate)
        {
            Codes.Add(code);
            return Task.FromResult(Format(Run(code)));
        }
    }

    // mtime is unix ms and never repeats, like a file system clock the app's Date.now() agrees with.
    private void Write(string path, string text)
    {
        _notes[path] = text;
        _clock = Math.Max(_clock + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _mtimes[path] = _clock;
        if (!StatLags) _stats[path] = (_clock, text.Length);
        if (!CacheLags) Reindex(path);
    }

    // null = undefined (prints nothing).
    private string? Run(string code)
    {
        try
        {
            var value = _engine.Evaluate(code).UnwrapIfPromise();
            return value.IsUndefined() ? null : "=> " + value.ToString();
        }
        catch (JavaScriptException e)
        {
            return "Error: " + e.Message;
        }
        catch (PromiseRejectedException e)
        {
            return "Error: " + Message(e.RejectedValue);
        }
    }

    private static string Message(JsValue v) =>
        v.IsObject() && v.AsObject().Get("message") is { } m && m.IsString() ? m.AsString() : v.ToString();

    private static Outcome<string> Format(string? stdout) => stdout switch
    {
        null or "" => Outcome<string>.Fail("obsidian-no-output", "Empty stdout."),
        _ when stdout.StartsWith("Error: ", StringComparison.Ordinal) => Outcome<string>.Fail("obsidian-error", stdout[7..]),
        _ when stdout.StartsWith("=> ", StringComparison.Ordinal) => new Outcome<string>.Ok(stdout[3..]),
        _ => Outcome<string>.Fail("obsidian-error", stdout),
    };
}
