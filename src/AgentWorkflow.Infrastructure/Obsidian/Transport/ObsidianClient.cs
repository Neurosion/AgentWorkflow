using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Primitives;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Obsidian.Transport;

// Store answers (not found, stale token, unsafe id) are Outcomes; transport failures (5xx, timeout) throw.
public sealed partial class ObsidianClient(
    HttpClient http, IOptionsMonitor<ObsidianOptions> options, TimeProvider time, TempNoteSweeper sweeper, ILogger<ObsidianClient> logger)
    : ITempNoteStore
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

    // POST creates an absent file with exactly this body, so the unique temp note holds the whole note;
    // MOVE without overwrite then publishes it in one step or answers 409 when the id is taken.
    // A racing create can slip past that check; the nonce re-read detects only some of that. Parent-reserved ids prevent it.
    public async Task<Outcome<WorkItemId>> CreateNoteAsync(WorkItemId id, string markdown, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var current = options.CurrentValue;
        if (NoteFileName(id) is not { } fileName)
        {
            return Outcome.Fail<WorkItemId>(Unsafe(id));
        }

        await sweeper.SweepIfDueAsync(this, ct);
        var nonce = new CreateNonce();
        var temp = TempNoteName.New(time.GetUtcNow());
        var tempUri = TempNoteUri(temp, current);
        using (var post = new HttpRequestMessage(HttpMethod.Post, tempUri) { Content = new StringContent(nonce.Stamp(markdown), Encoding.UTF8, MarkdownMediaType) })
        using (var posted = await SendAsync(post, current, ct))
        {
            posted.EnsureSuccessStatusCode();
        }

        using var move = new HttpRequestMessage(new HttpMethod("MOVE"), tempUri);
        move.Headers.Add("Destination", VaultPath(current.NotesFolder, fileName));
        move.Headers.Add("Allow-Overwrite", "false");
        HttpStatusCode status;
        try
        {
            using var moved = await SendAsync(move, current, ct);
            status = moved.StatusCode;
            if (status != HttpStatusCode.Conflict)
            {
                moved.EnsureSuccessStatusCode();
            }
        }
        catch
        {
            await DiscardTempNoteAsync(temp);
            throw;
        }

        if (status == HttpStatusCode.Conflict)
        {
            await DiscardTempNoteAsync(temp);
            return AlreadyExists(id);
        }

        // Missing after a successful MOVE also means this create's note did not survive. A later overwrite goes unseen.
        return await GetNoteAsync(id, ct) is Outcome<string>.Ok { Value: var note } && nonce.IsIn(note) ? Outcome.Ok(id) : AlreadyExists(id);
    }

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(JsonNode jsonLogic, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jsonLogic);
        var current = options.CurrentValue;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(current.BaseAddress, "search/"))
        {
            // The plugin matches Content-Type exactly; StringContent's charset parameter makes it 400.
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(jsonLogic.ToJsonString())),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(JsonLogicMediaType);
        using var response = await SendAsync(request, current, ct);
        response.EnsureSuccessStatusCode();
        return SearchHit.ParseAll(await response.Content.ReadAsByteArrayAsync(ct));
    }

    async Task<IReadOnlyList<string>> ITempNoteStore.ListTempNotesAsync(CancellationToken ct)
    {
        var current = options.CurrentValue;
        using var request = Get(new Uri(current.BaseAddress, $"vault/{VaultPath(current.TempFolder)}/"), JsonMediaType);
        using var response = await SendAsync(request, current, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }

        response.EnsureSuccessStatusCode();
        var listing = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        return listing?["files"] is JsonArray files
            ? [.. files.Select(f => f?.GetValueKind() == JsonValueKind.String ? (string?)f : null).OfType<string>()]
            : throw new InvalidOperationException("Temp folder listing has no files array.");
    }

    async Task ITempNoteStore.DeleteTempNoteAsync(TempNoteName name, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(name);
        var current = options.CurrentValue;
        // Default DELETE moves to trash, where every discarded temp note would pile up.
        using var request = new HttpRequestMessage(HttpMethod.Delete, new Uri(TempNoteUri(name, current) + "?permanent=true"));
        using var response = await SendAsync(request, current, ct);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            response.EnsureSuccessStatusCode();
        }
    }

    // Best effort: a leftover is swept later, and a cleanup error must not replace the create's own result.
    // Not the caller's token: cleanup should still run after a cancelled MOVE; Timeout bounds it.
    private async Task DiscardTempNoteAsync(TempNoteName name)
    {
        try
        {
            await ((ITempNoteStore)this).DeleteTempNoteAsync(name, CancellationToken.None);
        }
        catch (Exception e) when (e is HttpRequestException or TimeoutException)
        {
            LogDiscardFailed(e, name.Value);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete temp note {TempNote}; the sweep retries it later.")]
    private partial void LogDiscardFailed(Exception e, string tempNote);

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
            // The plugin refuses this one note (unparseable frontmatter, usually); the store itself is up.
            case HttpStatusCode.BadRequest:
                return Outcome.Fail<T>(new Violation(ViolationCode.MalformedNote, $"Note for '{id}' could not be read: {response.ReasonPhrase}.", id.Value));
            default:
                response.EnsureSuccessStatusCode();
                return null;
        }
    }

    private static Uri? NoteUri(WorkItemId id, ObsidianOptions current) =>
        NoteFileName(id) is { } fileName ? VaultUri(current, VaultPath(current.NotesFolder, fileName)) : null;

    // The id becomes a path segment, so anything that could leave the notes folder is refused before any request.
    internal static string? NoteFileName(WorkItemId id)
    {
        var name = id.Value;
        return name.Contains("..", StringComparison.Ordinal) || name.IndexOfAny(['/', '\\', ':']) >= 0 || name.Any(char.IsControl)
            ? null
            : $"{name}.md";
    }

    private static Uri TempNoteUri(TempNoteName name, ObsidianOptions current) =>
        VaultUri(current, VaultPath(current.TempFolder, name.Value));

    private static Uri VaultUri(ObsidianOptions current, string vaultPath) => new(current.BaseAddress, "vault/" + vaultPath);

    // Vault-relative and percent-encoded per segment: the form both URLs and the MOVE Destination header take.
    private static string VaultPath(string folder, params string[] names) =>
        string.Join('/', folder.Split('/', StringSplitOptions.RemoveEmptyEntries).Concat(names).Select(Uri.EscapeDataString));

    private static Outcome<WorkItemId> AlreadyExists(WorkItemId id) =>
        Outcome.Fail<WorkItemId>(new Violation(ViolationCode.AlreadyExists, $"Note for '{id}' already exists.", id.Value));

    private static Violation Unsafe(WorkItemId id) =>
        new(ViolationCode.Rejected, "Item id is not a safe note name.", id.Value);
}
