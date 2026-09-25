using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Primitives;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Obsidian.Transport;

// Store answers (not found, stale token, unsafe id) are Outcomes; transport failures (5xx, timeout) throw.
public sealed class ObsidianClient(HttpClient http, IOptionsMonitor<ObsidianOptions> options, TimeProvider time)
{
    private const string DocumentMapMediaType = "application/vnd.olrapi.document-map+json";
    private const string JsonLogicMediaType = "application/vnd.olrapi.jsonlogic+json";
    private const string JsonMediaType = "application/json";
    private const string MarkdownMediaType = "text/markdown";

    public Task<Outcome<ConcurrencyToken>> GetVersionAsync(WorkItemId id, CancellationToken ct) =>
        SendToNoteAsync(id, uri => Get(uri, DocumentMapMediaType), async response =>
        {
            var map = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            var version = (string?)map?["version"];
            return string.IsNullOrWhiteSpace(version)
                ? throw new InvalidOperationException($"Document map for '{id}' has no version; the plugin must serve markdown-patch v2.")
                : new ConcurrencyToken(version);
        }, ct);

    // Read after GetVersionAsync: an edit in between leaves the token older than the content, so the next PATCH gets 412 rather than losing it.
    public Task<Outcome<string>> GetNoteAsync(WorkItemId id, CancellationToken ct) =>
        SendToNoteAsync(id, uri => Get(uri, MarkdownMediaType), response => response.Content.ReadAsStringAsync(ct), ct);

    // Returns the patched document. No retry on 412: the caller must re-read and re-decide.
    public Task<Outcome<string>> PatchAsync(WorkItemId id, PatchInstruction instruction, ConcurrencyToken ifMatch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(instruction);
        ArgumentNullException.ThrowIfNull(ifMatch);
        return SendToNoteAsync(
            id,
            uri => new HttpRequestMessage(HttpMethod.Patch, uri)
            {
                Content = new StringContent(instruction.ToJson(ifMatch).ToJsonString(), Encoding.UTF8, JsonMediaType),
            },
            response => response.Content.ReadAsStringAsync(ct),
            ct);
    }

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(JsonNode jsonLogic, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jsonLogic);
        var current = options.CurrentValue;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(current.BaseAddress, "search/"))
        {
            Content = new StringContent(jsonLogic.ToJsonString(), Encoding.UTF8, JsonLogicMediaType),
        };
        using var response = await SendAsync(request, current, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonSerializer.DeserializeAsync<List<SearchHit>>(stream, JsonSerializerOptions.Web, ct)
            ?? throw new InvalidOperationException("Search returned null.");
    }

    private async Task<Outcome<T>> SendToNoteAsync<T>(WorkItemId id, Func<Uri, HttpRequestMessage> build, Func<HttpResponseMessage, Task<T>> read, CancellationToken ct)
    {
        var current = options.CurrentValue;
        if (NoteUri(id, current) is not { } uri)
        {
            return Outcome.Fail<T>(Unsafe(id));
        }

        using var request = build(uri);
        using var response = await SendAsync(request, current, ct);
        return StoreRefusal<T>(response, id) ?? Outcome.Ok(await read(response));
    }

    private static HttpRequestMessage Get(Uri uri, string mediaType)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, ObsidianOptions current, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(current.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", current.ApiKey);
        }

        using var timeout = new CancellationTokenSource(current.Timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, linked.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Obsidian {request.Method} {request.RequestUri} exceeded {current.Timeout}.");
        }
    }

    private static Outcome<T>? StoreRefusal<T>(HttpResponseMessage response, WorkItemId id)
    {
        switch (response.StatusCode)
        {
            case HttpStatusCode.NotFound:
                return Outcome.Fail<T>(new Violation(ViolationCode.NotFound, $"Note for '{id}' not found.", id.Value));
            case HttpStatusCode.PreconditionFailed:
                return Outcome.Fail<T>(new Violation(ViolationCode.PreconditionFailed, $"Note for '{id}' changed since it was read.", id.Value));
            default:
                response.EnsureSuccessStatusCode();
                return null;
        }
    }

    // The id becomes a path segment, so anything that could leave the notes folder is refused before any request.
    private static Uri? NoteUri(WorkItemId id, ObsidianOptions current)
    {
        var name = id.Value;
        if (name.Contains("..", StringComparison.Ordinal) || name.IndexOfAny(['/', '\\', ':']) >= 0 || name.Any(char.IsControl))
        {
            return null;
        }

        var segments = current.NotesFolder.Split('/', StringSplitOptions.RemoveEmptyEntries).Append($"{name}.md");
        return new Uri(current.BaseAddress, "vault/" + string.Join('/', segments.Select(Uri.EscapeDataString)));
    }

    private static Violation Unsafe(WorkItemId id) =>
        new(ViolationCode.Rejected, "Item id is not a safe note name.", id.Value);
}
