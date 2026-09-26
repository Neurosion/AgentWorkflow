using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Infrastructure.Obsidian.Legacy.Parsing;
using AgentWorkflow.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Infrastructure.Obsidian.Transport;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;

// Serves notes by vault path; search runs the JsonLogic query against each note like the plugin.
internal sealed class FakeVault
{
    private readonly Dictionary<string, (string Version, string Markdown)> _notes = new(StringComparer.Ordinal);

    public FakeVault(string notesFolder = "notes")
    {
        Options.NotesFolder = notesFolder;
        Handler = new FakeObsidianHandler((request, _) => Task.FromResult(Respond(request)));
    }

    public ObsidianOptions Options { get; } = new() { BaseAddress = new Uri("https://obsidian.test/"), Timeout = TimeSpan.FromSeconds(5) };

    public ObsidianReadingOptions Reading { get; } = new();

    public LegacyReadingOptions Legacy { get; } = new();

    public FakeObsidianHandler Handler { get; }

    // Search hits that aren't notes (other folders, temp notes, hostile names).
    public List<string> ExtraHits { get; } = [];

    // Hits served verbatim for every query: result JSON the serializer would refuse to build.
    public List<(string Filename, string ResultJson)> RawHits { get; } = [];

    public IEnumerable<RecordedRequest> Writes => Handler.Requests.Where(r => r.Method != HttpMethod.Get && !r.Uri.AbsolutePath.EndsWith("/search/", StringComparison.Ordinal));

    public FakeVault Add(string id, string markdown, string version = "v1") => AddPath(Path(id), markdown, version);

    public FakeVault AddPath(string path, string markdown, string version = "v1")
    {
        _notes[path] = (version, markdown);
        return this;
    }

    public string Path(string id) => Options.NotesFolder.Length == 0 ? $"{id}.md" : $"{Options.NotesFolder}/{id}.md";

    public ObsidianWorkItemReader Reader(HttpMessageHandler? handler = null)
    {
        var time = new FakeTimeProvider();
        var client = new ObsidianClient(
            new HttpClient(handler ?? Handler), Monitor(Options), time, new TempNoteSweeper(Monitor(Options), time, NullLogger<TempNoteSweeper>.Instance),
            NullLogger<ObsidianClient>.Instance);
        return new ObsidianWorkItemReader(client, Monitor(Options), Monitor(Reading), Monitor(Legacy));
    }

    private static IOptionsMonitor<T> Monitor<T>(T value)
    {
        var monitor = Substitute.For<IOptionsMonitor<T>>();
        monitor.CurrentValue.Returns(value);
        return monitor;
    }

    private HttpResponseMessage Respond(RecordedRequest request)
    {
        if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/search/")
        {
            return FakeObsidianHandler.Response(HttpStatusCode.OK, Search(JsonNode.Parse(request.Body)!));
        }

        var path = Uri.UnescapeDataString(request.Uri.AbsolutePath["/vault/".Length..]);
        if (request.Method != HttpMethod.Get || !_notes.TryGetValue(path, out var note))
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
}
