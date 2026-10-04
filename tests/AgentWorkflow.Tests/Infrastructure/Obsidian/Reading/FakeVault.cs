using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Infrastructure.Obsidian.Ids;
using AgentWorkflow.Infrastructure.Obsidian.Legacy.Parsing;
using AgentWorkflow.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Infrastructure.Obsidian.Transport;
using AgentWorkflow.Infrastructure.Obsidian.Writing;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;

// Serves notes by vault path; search runs the JsonLogic query against each note like the plugin.
// PATCH (token-checked, bumps the version), POST, MOVE and DELETE change the notes, so writes read back for real.
internal sealed class FakeVault
{
    private readonly Dictionary<string, (string Version, string Markdown)> _notes = new(StringComparer.Ordinal);
    private int _versions = 100;

    public FakeVault(string notesFolder = "notes")
    {
        Options.NotesFolder = notesFolder;
        Handler = new FakeObsidianHandler(async (request, _) =>
            !IsSearch(request) && InterceptAsync is { } intercept && await intercept(request) is { } answered ? answered : Respond(request));
    }

    public ObsidianOptions Options { get; } = new() { BaseAddress = new Uri("https://obsidian.test/"), Timeout = TimeSpan.FromSeconds(5) };

    public ObsidianReadingOptions Reading { get; } = new();

    public LegacyReadingOptions Legacy { get; } = new();

    // Link names the workflows declare, as the reader's catalog sees them.
    public HashSet<string> LinkNames { get; } = [];

    private sealed class FixedNames(HashSet<string> names) : ILinkNames
    {
        public IReadOnlySet<string> Names => names;
    }

    public FakeObsidianHandler Handler { get; }

    // Search hits that aren't notes (other folders, temp notes, hostile names).
    public List<string> ExtraHits { get; } = [];

    // Hits served verbatim for every query: result JSON the serializer would refuse to build.
    public List<(string Filename, string ResultJson)> RawHits { get; } = [];

    public IEnumerable<RecordedRequest> Writes => Handler.Requests.Where(r => r.Method != HttpMethod.Get && !r.Uri.AbsolutePath.EndsWith("/search/", StringComparison.Ordinal));

    // Answers a request instead of the vault when it returns non-null (fault injection).
    public Func<RecordedRequest, HttpResponseMessage?>? Intercept { get; set; }

    // Async fault injection, run before Intercept: lets a test finish a racing operation mid-request.
    public Func<RecordedRequest, Task<HttpResponseMessage?>>? InterceptAsync { get; set; }

    public string? Markdown(string id) => _notes.TryGetValue(Path(id), out var note) ? note.Markdown : null;

    public string? Version(string id) => _notes.TryGetValue(Path(id), out var note) ? note.Version : null;

    public FakeVault Add(string id, string markdown, string version = "v1") => AddPath(Path(id), markdown, version);

    public FakeVault AddPath(string path, string markdown, string version = "v1")
    {
        _notes[path] = (version, markdown);
        return this;
    }

    public string Path(string id) => Options.NotesFolder.Length == 0 ? $"{id}.md" : $"{Options.NotesFolder}/{id}.md";

    public ObsidianWorkItemReader Reader(HttpMessageHandler? handler = null) =>
        new(Client(handler), Monitor(Options), Monitor(Reading), Monitor(Legacy), new FixedNames(LinkNames));

    public ObsidianWorkItemWriter Writer() => new(Client(null), Monitor(Reading));

    public ObsidianChildIdAllocator Allocator() => new(Client(null), Reader(), Monitor(Reading));

    private ObsidianClient Client(HttpMessageHandler? handler)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero));
        return new ObsidianClient(
            new HttpClient(handler ?? Handler), Monitor(Options), time, new TempNoteSweeper(Monitor(Options), time, NullLogger<TempNoteSweeper>.Instance),
            NullLogger<ObsidianClient>.Instance);
    }

    private static IOptionsMonitor<T> Monitor<T>(T value)
    {
        var monitor = Substitute.For<IOptionsMonitor<T>>();
        monitor.CurrentValue.Returns(value);
        return monitor;
    }

    private HttpResponseMessage Respond(RecordedRequest request)
    {
        if (IsSearch(request))
        {
            return FakeObsidianHandler.Response(HttpStatusCode.OK, Search(JsonNode.Parse(request.Body)!));
        }

        if (Intercept?.Invoke(request) is { } intercepted)
        {
            return intercepted;
        }

        var path = Uri.UnescapeDataString(request.Uri.AbsolutePath["/vault/".Length..]);
        if (request.Method != HttpMethod.Get)
        {
            return Write(request, path);
        }

        if (!_notes.TryGetValue(path, out var note))
        {
            return FakeObsidianHandler.Response(HttpStatusCode.NotFound, """{"errorCode":40400}""");
        }

        return request.Headers["Accept"].Contains("document-map", StringComparison.Ordinal)
            ? FakeObsidianHandler.Response(HttpStatusCode.OK, JsonSerializer.Serialize(new { version = note.Version }), "application/vnd.olrapi.document-map+json")
            : FakeObsidianHandler.Response(HttpStatusCode.OK, note.Markdown, "text/markdown");
    }

    // Plugin semantics: every note evaluated against {frontmatter, path}; truthy results only.
    private string Search(JsonNode query)
    {
        var hits = _notes
            .Select(n => (Filename: n.Key, Result: JsonLogic.Apply(query, PluginNote.Context(n.Key, n.Value.Markdown, yaml11: false))))
            .Where(h => JsonLogic.Truthy(h.Result))
            .Concat(ExtraHits.Select(k => (Filename: k, Result: (JsonNode?)JsonValue.Create(true))));
        var raw = RawHits.Select(h => $"{{\"filename\":{JsonSerializer.Serialize(h.Filename)},\"result\":{h.ResultJson}}}");
        return $"[{string.Join(',', hits.Select(h => new JsonObject { ["filename"] = h.Filename, ["result"] = h.Result?.DeepClone() }.ToJsonString()).Concat(raw))}]";
    }

    private HttpResponseMessage Write(RecordedRequest request, string path)
    {
        switch (request.Method.Method)
        {
            case "POST":
                _notes[path] = (NextVersion(), request.Body);
                return FakeObsidianHandler.Response(HttpStatusCode.NoContent);
            case "MOVE":
                var destination = Uri.UnescapeDataString(request.Headers["Destination"]);
                if (_notes.ContainsKey(destination))
                {
                    return FakeObsidianHandler.Response(HttpStatusCode.Conflict);
                }

                if (!_notes.Remove(path, out var moved))
                {
                    return FakeObsidianHandler.Response(HttpStatusCode.NotFound);
                }

                _notes[destination] = (NextVersion(), moved.Markdown);
                return FakeObsidianHandler.Response(HttpStatusCode.NoContent);
            case "DELETE":
                return FakeObsidianHandler.Response(_notes.Remove(path) ? HttpStatusCode.NoContent : HttpStatusCode.NotFound);
            case "PATCH" when _notes.TryGetValue(path, out var note):
                var patch = JsonNode.Parse(request.Body)!;
                if ((string?)patch["ifMatch"] != note.Version)
                {
                    return FakeObsidianHandler.Response(HttpStatusCode.PreconditionFailed, """{"errorCode":41200}""");
                }

                var patched = VaultPatch.Apply(note.Markdown, patch);
                if (patched is null)
                {
                    return FakeObsidianHandler.Response(HttpStatusCode.BadRequest, """{"errorCode":40080}""");
                }

                _notes[path] = (NextVersion(), patched);
                return FakeObsidianHandler.Response(HttpStatusCode.OK, patched, "text/markdown");
            default:
                return FakeObsidianHandler.Response(HttpStatusCode.NotFound, """{"errorCode":40400}""");
        }
    }

    private static bool IsSearch(RecordedRequest request) => request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/search/";

    private string NextVersion() => $"v{++_versions}";
}
