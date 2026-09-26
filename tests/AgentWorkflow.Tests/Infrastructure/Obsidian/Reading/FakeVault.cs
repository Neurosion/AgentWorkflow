using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Infrastructure.Obsidian.Legacy.Parsing;
using AgentWorkflow.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Infrastructure.Obsidian.Transport;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;

// Serves notes by vault path. Search can't run JsonLogic here, so the translated query returns every note
// (a legal superset); the legacy and parent-link searches are answered from the notes themselves.
internal sealed partial class FakeVault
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

    public IEnumerable<RecordedRequest> Writes => Handler.Requests.Where(r => r.Method != HttpMethod.Get && !r.Uri.AbsolutePath.EndsWith("/search/", StringComparison.Ordinal));

    [GeneratedRegex(@"^parent:\s*""(?<link>\[\[[^\]]+\]\])""", RegexOptions.Multiline)]
    private static partial Regex ParentLine();

    [GeneratedRegex(@"^type:", RegexOptions.Multiline)]
    private static partial Regex TypeLine();

    public FakeVault Add(string id, string markdown, string version = "v1") => AddPath(Path(id), markdown, version);

    public FakeVault AddPath(string path, string markdown, string version = "v1")
    {
        _notes[path] = (version, markdown);
        return this;
    }

    public string Path(string id) => Options.NotesFolder.Length == 0 ? $"{id}.md" : $"{Options.NotesFolder}/{id}.md";

    public ObsidianWorkItemReader Reader()
    {
        var time = new FakeTimeProvider();
        var client = new ObsidianClient(
            new HttpClient(Handler), Monitor(Options), time, new TempNoteSweeper(Monitor(Options), time, NullLogger<TempNoteSweeper>.Instance),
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

    private string Search(JsonNode query)
    {
        IEnumerable<(string Filename, JsonNode? Result)> hits;
        if (JsonNode.DeepEquals(query, JsonLogicTranslator.ParentLinks))
        {
            hits = _notes.Select(n => (n.Key, ParentLine().Match(Frontmatter(n.Value.Markdown)) is { Success: true } m ? (JsonNode?)JsonValue.Create(m.Groups["link"].Value) : null))
                .Where(h => h.Item2 is not null);
        }
        else if (JsonNode.DeepEquals(query, JsonLogicTranslator.LegacyNotes))
        {
            hits = _notes.Where(n => !TypeLine().IsMatch(Frontmatter(n.Value.Markdown))).Select(n => (n.Key, (JsonNode?)JsonValue.Create(true)));
        }
        else
        {
            hits = _notes.Keys.Concat(ExtraHits).Select(k => (k, (JsonNode?)JsonValue.Create(true)));
        }

        return new JsonArray([.. hits.Select(h => new JsonObject { ["filename"] = h.Filename, ["result"] = h.Result })]).ToJsonString();
    }

    private static string Frontmatter(string markdown)
    {
        var end = markdown.IndexOf("\n---", 3, StringComparison.Ordinal);
        return markdown.StartsWith("---", StringComparison.Ordinal) && end > 0 ? markdown[..end] : "";
    }
}
